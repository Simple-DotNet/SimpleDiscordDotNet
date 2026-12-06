using System.Text.Json;
using SimpleDiscordNet.Commands;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Models;
using SimpleDiscordNet.Primitives;

namespace SimpleDiscordNet;

/// <summary>
/// DI-friendly abstraction for interacting with the Discord bot.
/// Implemented by <see cref="DiscordBot"/>.
/// </summary>
public interface IDiscordBot : IAsyncDisposable, IDisposable
{
    /// <summary>
    /// Manage custom per-guild command permissions at runtime.
    /// </summary>
    ICommandPermissions Permissions { get; }

    /// <summary>
    /// Current rate limit state and totals, for monitoring and dashboards.
    /// </summary>
    IRateLimitMonitor RateLimitMonitor { get; }

    /// <summary>
    /// The gateway connections this process runs, with their status, latency, guilds and event rates.
    /// An unsharded bot has one entry, shard 0 of 1. A distributed coordinator runs none itself.
    /// </summary>
    IReadOnlyList<Sharding.ShardInfo> Shards { get; }

    /// <summary>
    /// One shard this process runs, or null if it doesn't run that shard.
    /// </summary>
    Sharding.ShardInfo? GetShard(int shardId);

    // Lifecycle
    /// <summary>
    /// Starts the bot and begins processing events asynchronously.
    /// </summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Synchronously starts the bot. Prefer <see cref="StartAsync"/> in async contexts.
    /// </summary>
    void Start();

    /// <summary>
    /// Stops the bot and disposes underlying resources, the same as DisposeAsync: queued messages are sent and the
    /// connections close cleanly first.
    /// </summary>
    Task StopAsync();

    /// <summary>
    /// Sends these servers' own command lists now: in each, the attribute commands registered per server for it
    /// (PerServer, [ServerList], ForServer), which may be none. Not needed in normal use.
    /// </summary>
    Task SyncSlashCommandsAsync(IEnumerable<string> guildIds, CancellationToken ct = default);

    /// <summary>
    /// Sends the bot's global command list now: only the commands registered globally (Global, [Global],
    /// [UserInstallable]), never those limited to servers. Not needed in normal use.
    /// </summary>
    Task SyncGlobalCommandsAsync(CancellationToken ct = default);

    // Presence management
    /// <summary>
    /// Sets the bot's online status (online, idle, dnd, invisible).
    /// Example: await bot.SetStatusAsync(PresenceStatus.DoNotDisturb);
    /// </summary>
    Task SetStatusAsync(PresenceStatus status);

    /// <summary>
    /// Sets the bot's online status using a raw string.
    /// Example: await bot.SetStatusAsync("dnd");
    /// </summary>
    Task SetStatusAsync(string status);

    /// <summary>
    /// Sets the bot's presence to "Playing {name}".
    /// Example: await bot.SetGameAsync("Minecraft");
    /// </summary>
    Task SetGameAsync(string name, string status = "online");

    /// <summary>
    /// Sets the bot's presence to "Watching {name}".
    /// Example: await bot.SetWatchingAsync("YouTube");
    /// </summary>
    Task SetWatchingAsync(string name, string status = "online");

    /// <summary>
    /// Sets the bot's presence to "Listening to {name}".
    /// Example: await bot.SetListeningAsync("Spotify");
    /// </summary>
    Task SetListeningAsync(string name, string status = "online");

    /// <summary>
    /// Sets the bot's presence to "Streaming {name}" with a Twitch/YouTube URL.
    /// Example: await bot.SetStreamingAsync("Live coding!", "https://twitch.tv/myChannel");
    /// </summary>
    Task SetStreamingAsync(string name, string url, string status = "online");

    /// <summary>
    /// Sets the bot's presence to "Competing in {name}".
    /// Example: await bot.SetCompetingAsync("a tournament");
    /// </summary>
    Task SetCompetingAsync(string name, string status = "online");

    /// <summary>
    /// Full presence control. Sets status and activities across all gateway connections.
    /// Example: await bot.SetPresenceAsync("dnd", [BotActivity.Game("hidden")]);
    /// </summary>
    Task SetPresenceAsync(string status, BotActivity[]? activities = null, long? since = null, bool afk = false);

    /// <summary>
    /// Full presence control using enum status.
    /// Example: await bot.SetPresenceAsync(PresenceStatus.DoNotDisturb, [BotActivity.Game("invisible")]);
    /// </summary>
    Task SetPresenceAsync(PresenceStatus status, BotActivity[]? activities = null, long? since = null, bool afk = false);

    // Convenience REST APIs - Messaging
    /// <summary>
    /// Sends a simple text message to the specified channel.
    /// </summary>
    Task<DiscordMessage?> SendMessageAsync(string channelId, string content, EmbedBuilder? embed = null, CancellationToken ct = default);

    /// <summary>
    /// Sends a simple text message to the specified channel.
    /// </summary>
    Task<DiscordMessage?> SendMessageAsync(ulong channelId, string content, EmbedBuilder? embed = null, CancellationToken ct = default);

    /// <summary>
    /// Sends a simple text message to the specified channel.
    /// </summary>
    Task<DiscordMessage?> SendMessageAsync(DiscordChannel channel, string content, EmbedBuilder? embed = null, CancellationToken ct = default);

    /// <summary>
    /// Sends a message using a MessageBuilder to the specified channel.
    /// </summary>
    Task<DiscordMessage?> SendMessageAsync(string channelId, MessageBuilder builder, CancellationToken ct = default);

    /// <summary>
    /// Sends a message using a MessageBuilder to the specified channel.
    /// </summary>
    Task<DiscordMessage?> SendMessageAsync(ulong channelId, MessageBuilder builder, CancellationToken ct = default);

    /// <summary>
    /// Sends a message using a MessageBuilder to the specified channel.
    /// </summary>
    Task<DiscordMessage?> SendMessageAsync(DiscordChannel channel, MessageBuilder builder, CancellationToken ct = default);

    /// <summary>
    /// Sends a message with a single file attachment to the specified channel.
    /// </summary>
    Task<DiscordMessage?> SendAttachmentAsync(string channelId, string content, string fileName, ReadOnlyMemory<byte> data, EmbedBuilder? embed = null, CancellationToken ct = default);

    /// <summary>
    /// Sends a message with a single file attachment to the specified channel.
    /// </summary>
    Task<DiscordMessage?> SendAttachmentAsync(ulong channelId, string content, string fileName, ReadOnlyMemory<byte> data, EmbedBuilder? embed = null, CancellationToken ct = default);

    /// <summary>
    /// Sends a message with a single file attachment to the specified channel.
    /// </summary>
    Task<DiscordMessage?> SendAttachmentAsync(DiscordChannel channel, string content, string fileName, ReadOnlyMemory<byte> data, EmbedBuilder? embed = null, CancellationToken ct = default);

    // Convenience REST APIs - Retrieval
    /// <summary>
    /// Retrieves a guild by its id. A server this process doesn't run (another worker's, or another process's of a
    /// <c>WithSharding(id, total)</c> setup) is always read from Discord and never kept in the cache, since no event of it
    /// would refresh or remove a cached copy; the same goes for its channels and roles.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve the guild from cache first (default: true), for a server this process runs. If false, always fetches from Discord API.</param>
    ValueTask<DiscordGuild?> GetGuildAsync(string guildId, CancellationToken ct = default, bool useCache = true);

    /// <summary>
    /// Retrieves a guild by its id. A server this process doesn't run is always read from Discord and never kept in the
    /// cache (see the string overload).
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve the guild from cache first (default: true), for a server this process runs. If false, always fetches from Discord API.</param>
    ValueTask<DiscordGuild?> GetGuildAsync(ulong guildId, CancellationToken ct = default, bool useCache = true);

    /// <summary>
    /// Retrieves all channels for a guild. The cache is used and refreshed only for a server this process runs (and has
    /// cached); for any other server the channels are always read from Discord and never kept.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve channels from cache first (default: true), for a server this process runs. If false, always fetches from Discord API.</param>
    ValueTask<IEnumerable<DiscordChannel>> GetGuildChannelsAsync(string guildId, CancellationToken ct = default, bool useCache = true);

    /// <summary>
    /// Retrieves all channels for a guild. Kept in the cache only for a server this process runs (see the string overload).
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve channels from cache first (default: true), for a server this process runs. If false, always fetches from Discord API.</param>
    ValueTask<IEnumerable<DiscordChannel>> GetGuildChannelsAsync(ulong guildId, CancellationToken ct = default, bool useCache = true);

    /// <summary>
    /// Retrieves all channels for a guild. Kept in the cache only for a server this process runs (see the string overload).
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve channels from cache first (default: true), for a server this process runs. If false, always fetches from Discord API.</param>
    ValueTask<IEnumerable<DiscordChannel>> GetGuildChannelsAsync(DiscordGuild guild, CancellationToken ct = default, bool useCache = true);

    /// <summary>
    /// Retrieves all roles for a guild. The cache is used and refreshed only for a server this process runs (and has
    /// cached); for any other server the roles are always read from Discord and never kept.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve roles from cache first (default: true), for a server this process runs. If false, always fetches from Discord API.</param>
    ValueTask<IEnumerable<DiscordRole>> GetGuildRolesAsync(string guildId, CancellationToken ct = default, bool useCache = true);

    /// <summary>
    /// Retrieves all roles for a guild. Kept in the cache only for a server this process runs (see the string overload).
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve roles from cache first (default: true), for a server this process runs. If false, always fetches from Discord API.</param>
    ValueTask<IEnumerable<DiscordRole>> GetGuildRolesAsync(ulong guildId, CancellationToken ct = default, bool useCache = true);

    /// <summary>
    /// Retrieves all roles for a guild. Kept in the cache only for a server this process runs (see the string overload).
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve roles from cache first (default: true), for a server this process runs. If false, always fetches from Discord API.</param>
    ValueTask<IEnumerable<DiscordRole>> GetGuildRolesAsync(DiscordGuild guild, CancellationToken ct = default, bool useCache = true);

    /// <summary>
    /// Lists members of a guild with pagination support.
    /// </summary>
    Task<IEnumerable<DiscordMember>> ListGuildMembersAsync(string guildId, int limit = 1000, string? after = null, CancellationToken ct = default);

    /// <summary>
    /// Lists members of a guild with pagination support.
    /// </summary>
    Task<IEnumerable<DiscordMember>> ListGuildMembersAsync(ulong guildId, int limit = 1000, string? after = null, CancellationToken ct = default);

    /// <summary>
    /// Lists members of a guild with pagination support.
    /// </summary>
    Task<IEnumerable<DiscordMember>> ListGuildMembersAsync(DiscordGuild guild, int limit = 1000, string? after = null, CancellationToken ct = default);

    /// <summary>
    /// Gets a user by their ID.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve the user from cache first (default: true). A cached user is refreshed only by what the bot sees (a message the user sends, a member event), so it can be out of date. If false, always fetches from Discord API.</param>
    ValueTask<DiscordUser?> GetUserAsync(string userId, CancellationToken ct = default, bool useCache = true);

    /// <summary>
    /// Gets a user by their ID.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve the user from cache first (default: true). A cached user is refreshed only by what the bot sees (a message the user sends, a member event), so it can be out of date. If false, always fetches from Discord API.</param>
    ValueTask<DiscordUser?> GetUserAsync(ulong userId, CancellationToken ct = default, bool useCache = true);

    /// <summary>
    /// Gets a guild member by guild ID and user ID.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve the member from cache first (default: true). The member is cached only where this process gets that server's member events (the GuildMembers intent, a cached server, its shard run here); otherwise it is always read from Discord. If false, always fetches from Discord API.</param>
    ValueTask<DiscordMember?> GetGuildMemberAsync(string guildId, string userId, CancellationToken ct = default, bool useCache = true);

    /// <summary>
    /// Gets a guild member by guild ID and user ID.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve the member from cache first (default: true). The member is cached only where this process gets that server's member events (the GuildMembers intent, a cached server, its shard run here); otherwise it is always read from Discord. If false, always fetches from Discord API.</param>
    ValueTask<DiscordMember?> GetGuildMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default, bool useCache = true);

    /// <summary>
    /// Adds a role to a guild member.
    /// </summary>
    Task AddRoleToMemberAsync(string guildId, string userId, string roleId, CancellationToken ct = default);

    /// <summary>
    /// Adds a role to a guild member.
    /// </summary>
    Task AddRoleToMemberAsync(ulong guildId, ulong userId, ulong roleId, CancellationToken ct = default);

    /// <summary>
    /// Removes a role from a guild member.
    /// </summary>
    Task RemoveRoleFromMemberAsync(string guildId, string userId, string roleId, CancellationToken ct = default);

    /// <summary>
    /// Removes a role from a guild member.
    /// </summary>
    Task RemoveRoleFromMemberAsync(ulong guildId, ulong userId, ulong roleId, CancellationToken ct = default);

    /// <summary>
    /// Modifies a guild member (nickname, roles, voice mute/deaf, timeout, etc).
    /// </summary>
    Task<DiscordMember?> ModifyGuildMemberAsync(string guildId, string userId, string? nick = null, IEnumerable<string>? roles = null, bool? mute = null, bool? deaf = null, DateTimeOffset? communicationDisabledUntil = null, string? channelId = null, CancellationToken ct = default);

    /// <summary>
    /// Modifies a guild member (nickname, roles, voice mute/deaf, timeout, etc).
    /// </summary>
    Task<DiscordMember?> ModifyGuildMemberAsync(ulong guildId, ulong userId, string? nick = null, IEnumerable<string>? roles = null, bool? mute = null, bool? deaf = null, DateTimeOffset? communicationDisabledUntil = null, ulong? channelId = null, CancellationToken ct = default);

    /// <summary>
    /// Kicks a member from the guild. Requires KICK_MEMBERS permission.
    /// </summary>
    Task KickMemberAsync(string guildId, string userId, CancellationToken ct = default, string? reason = null);

    /// <summary>
    /// Bans a user from the guild. Requires BAN_MEMBERS permission.
    /// </summary>
    Task BanMemberAsync(string guildId, string userId, int? deleteMessageDays = null, CancellationToken ct = default, string? reason = null);

    /// <summary>
    /// Unbans a user from the guild. Requires BAN_MEMBERS permission.
    /// </summary>
    Task UnbanMemberAsync(string guildId, string userId, CancellationToken ct = default, string? reason = null);

    /// <summary>
    /// Gets a list of banned users in the guild. Requires BAN_MEMBERS permission.
    /// </summary>
    Task<IEnumerable<DiscordBan>> GetGuildBansAsync(string guildId, CancellationToken ct = default);

    /// <summary>
    /// Gets a list of banned users in the guild. Requires BAN_MEMBERS permission.
    /// </summary>
    Task<IEnumerable<DiscordBan>> GetGuildBansAsync(ulong guildId, CancellationToken ct = default);

    /// <summary>
    /// Gets a specific ban by user ID. Requires BAN_MEMBERS permission.
    /// </summary>
    Task<DiscordBan?> GetGuildBanAsync(string guildId, string userId, CancellationToken ct = default);

    /// <summary>
    /// Gets a specific ban by user ID. Requires BAN_MEMBERS permission.
    /// </summary>
    Task<DiscordBan?> GetGuildBanAsync(ulong guildId, ulong userId, CancellationToken ct = default);

    /// <summary>
    /// Timeouts a guild member for a specified duration.
    /// </summary>
    Task<DiscordMember?> TimeoutMemberAsync(string guildId, string userId, TimeSpan duration, CancellationToken ct = default, string? reason = null);

    /// <summary>
    /// Timeouts a guild member for a specified duration.
    /// </summary>
    Task<DiscordMember?> TimeoutMemberAsync(ulong guildId, ulong userId, TimeSpan duration, CancellationToken ct = default, string? reason = null);

    /// <summary>
    /// Removes a timeout from a guild member.
    /// </summary>
    Task<DiscordMember?> RemoveTimeoutMemberAsync(string guildId, string userId, CancellationToken ct = default, string? reason = null);

    /// <summary>
    /// Removes a timeout from a guild member.
    /// </summary>
    Task<DiscordMember?> RemoveTimeoutMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default, string? reason = null);

    /// <summary>
    /// Mutes a guild member in voice channels.
    /// </summary>
    Task<DiscordMember?> MuteMemberAsync(string guildId, string userId, CancellationToken ct = default);

    /// <summary>
    /// Mutes a guild member in voice channels.
    /// </summary>
    Task<DiscordMember?> MuteMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default);

    /// <summary>
    /// Unmutes a guild member in voice channels.
    /// </summary>
    Task<DiscordMember?> UnmuteMemberAsync(string guildId, string userId, CancellationToken ct = default);

    /// <summary>
    /// Unmutes a guild member in voice channels.
    /// </summary>
    Task<DiscordMember?> UnmuteMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default);

    /// <summary>
    /// Deafens a guild member in voice channels (prevents them from hearing audio).
    /// </summary>
    Task<DiscordMember?> DeafenMemberAsync(string guildId, string userId, CancellationToken ct = default);

    /// <summary>
    /// Deafens a guild member in voice channels (prevents them from hearing audio).
    /// </summary>
    Task<DiscordMember?> DeafenMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default);

    /// <summary>
    /// Undeafens a guild member in voice channels (allows them to hear audio).
    /// </summary>
    Task<DiscordMember?> UndeafenMemberAsync(string guildId, string userId, CancellationToken ct = default);

    /// <summary>
    /// Undeafens a guild member in voice channels (allows them to hear audio).
    /// </summary>
    Task<DiscordMember?> UndeafenMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default);

    /// <summary>
    /// Moves a guild member to a different voice channel. Member must be connected to voice.
    /// </summary>
    Task<DiscordMember?> MoveMemberToVoiceChannelAsync(string guildId, string userId, string channelId, CancellationToken ct = default);

    /// <summary>
    /// Moves a guild member to a different voice channel. Member must be connected to voice.
    /// </summary>
    Task<DiscordMember?> MoveMemberToVoiceChannelAsync(ulong guildId, ulong userId, ulong channelId, CancellationToken ct = default);

    /// <summary>
    /// Disconnects a guild member from voice channels by moving them to null channel.
    /// </summary>
    Task<DiscordMember?> DisconnectMemberFromVoiceAsync(string guildId, string userId, CancellationToken ct = default);

    /// <summary>
    /// Disconnects a guild member from voice channels by moving them to null channel.
    /// </summary>
    Task<DiscordMember?> DisconnectMemberFromVoiceAsync(ulong guildId, ulong userId, CancellationToken ct = default);

    /// <summary>
    /// Gets the audit log for a guild. Requires VIEW_AUDIT_LOG permission.
    /// </summary>
    Task<DiscordAuditLog?> GetAuditLogAsync(string guildId, ulong? userId = null, int? actionType = null, ulong? before = null, ulong? after = null, int limit = 50, CancellationToken ct = default);

    /// <summary>
    /// Gets the audit log for a guild. Requires VIEW_AUDIT_LOG permission.
    /// </summary>
    Task<DiscordAuditLog?> GetAuditLogAsync(ulong guildId, ulong? userId = null, int? actionType = null, ulong? before = null, ulong? after = null, int limit = 50, CancellationToken ct = default);

    /// <summary>
    /// Modifies a guild's settings (name, verification level, AFK channel, etc.). The changed server is kept in the cache
    /// only when this process runs its shard (see <see cref="GetGuildAsync(string, CancellationToken, bool)"/>).
    /// </summary>
    Task<DiscordGuild?> ModifyGuildAsync(string guildId, string? name = null, int? verificationLevel = null, int? defaultMessageNotifications = null, int? explicitContentFilter = null, string? afkChannelId = null, int? afkTimeout = null, string? ownerId = null, string? description = null, string? preferredLocale = null, CancellationToken ct = default);

    /// <summary>
    /// Prunes inactive members from a guild. Returns the number pruned, or null when Discord didn't count them; a refused call throws.
    /// </summary>
    Task<int?> PruneMembersAsync(string guildId, int days = 7, string[]? includeRoles = null, CancellationToken ct = default);

    /// <summary>
    /// Gets the number of members that would be pruned.
    /// </summary>
    Task<int?> GetPruneCountAsync(string guildId, int days = 7, string[]? includeRoles = null, CancellationToken ct = default);

    /// <summary>
    /// Makes the bot leave a guild.
    /// </summary>
    Task LeaveGuildAsync(string guildId, CancellationToken ct = default);

    /// <summary>
    /// Sends a direct message to a user by creating a DM channel and sending a message.
    /// </summary>
    Task<DiscordMessage?> SendDMAsync(string userId, string content, EmbedBuilder? embed = null, CancellationToken ct = default);

    /// <summary>
    /// Sends a direct message to a user by creating a DM channel and sending a message.
    /// </summary>
    Task<DiscordMessage?> SendDMAsync(ulong userId, string content, EmbedBuilder? embed = null, CancellationToken ct = default);

    /// <summary>
    /// Modifies the bot's own username and/or avatar. The avatar is base64 (PNG, JPEG or GIF) or a data URI; a URL is refused.
    /// </summary>
    Task<DiscordUser?> ModifyCurrentUserAsync(string? username = null, string? avatarBase64 = null, CancellationToken ct = default);

    /// <summary>
    /// Pins a message in a channel.
    /// </summary>
    Task PinMessageAsync(ulong channelId, ulong messageId, CancellationToken ct = default);

    /// <summary>
    /// Unpins a message in a channel.
    /// </summary>
    Task UnpinMessageAsync(ulong channelId, ulong messageId, CancellationToken ct = default);

    /// <summary>
    /// Creates a thread in a channel without a starting message.
    /// </summary>
    Task<DiscordChannel?> CreateThreadAsync(ulong channelId, string name, bool isPrivate = false, int? autoArchiveMinutes = null, CancellationToken ct = default);

    /// <summary>
    /// Starts a thread from an existing message.
    /// </summary>
    Task<DiscordChannel?> CreateThreadFromMessageAsync(ulong channelId, ulong messageId, string name, int? autoArchiveMinutes = null, CancellationToken ct = default);

    /// <summary>
    /// Creates a post in a forum or media channel.
    /// </summary>
    Task<DiscordMessage?> CreateForumPostAsync(ulong channelId, string title, MessageBuilder message, int? autoArchiveMinutes = null, CancellationToken ct = default);

    /// <summary>
    /// Gets a channel's archived threads.
    /// </summary>
    Task<IEnumerable<DiscordChannel>> GetArchivedThreadsAsync(ulong channelId, bool isPrivate = false, CancellationToken ct = default);

    /// <summary>
    /// Gets a guild's active threads.
    /// </summary>
    Task<IEnumerable<DiscordChannel>> GetActiveThreadsAsync(ulong guildId, CancellationToken ct = default);

    /// <summary>
    /// Forwards a message to another channel.
    /// </summary>
    Task<DiscordMessage?> ForwardMessageAsync(ulong toChannelId, ulong fromChannelId, ulong messageId, CancellationToken ct = default);

    /// <summary>
    /// Ends a poll early and returns the updated message.
    /// </summary>
    Task<DiscordMessage?> EndPollAsync(ulong channelId, ulong messageId, CancellationToken ct = default);

    /// <summary>
    /// Gets everyone who voted for a poll answer.
    /// </summary>
    Task<IEnumerable<DiscordUser>> GetPollVotersAsync(ulong channelId, ulong messageId, int answerId, CancellationToken ct = default);

    /// <summary>
    /// Finds members whose username or nickname starts with the query.
    /// </summary>
    Task<IEnumerable<DiscordMember>> SearchMembersAsync(ulong guildId, string query, int limit = 100, CancellationToken ct = default);

    /// <summary>
    /// Bans many users, removing duplicates and sending batches of 200, Discord's limit per request.
    /// </summary>
    Task<BulkBanResult?> BulkBanAsync(ulong guildId, IEnumerable<ulong> userIds, int? deleteMessageSeconds = null, CancellationToken ct = default, string? reason = null);

    /// <summary>
    /// Searches a guild's messages.
    /// </summary>
    Task<IEnumerable<DiscordMessage>> SearchMessagesAsync(ulong guildId, string content, int limit = 25, CancellationToken ct = default);

    /// <summary>
    /// Gets the emojis owned by your application.
    /// </summary>
    Task<IEnumerable<DiscordEmoji>> GetApplicationEmojisAsync(CancellationToken ct = default);

    /// <summary>
    /// Creates an emoji owned by your application. The image is base64 (PNG, JPEG, GIF, WebP or AVIF) or a data URI; a URL is refused.
    /// </summary>
    Task<DiscordEmoji?> CreateApplicationEmojiAsync(string name, string imageBase64, CancellationToken ct = default);

    /// <summary>
    /// Renames an emoji owned by your application.
    /// </summary>
    Task<DiscordEmoji?> ModifyApplicationEmojiAsync(string emojiId, string name, CancellationToken ct = default);

    /// <summary>
    /// Deletes an emoji owned by your application.
    /// </summary>
    Task DeleteApplicationEmojiAsync(string emojiId, CancellationToken ct = default);

    /// <summary>
    /// Deletes a message from a channel.
    /// </summary>
    Task DeleteMessageAsync(ulong channelId, ulong messageId, CancellationToken ct = default);

    /// <summary>
    /// Creates a new channel in a guild.
    /// </summary>
    Task<DiscordChannel?> CreateChannelAsync(string guildId, string name, ChannelType type, string? parentId = null, ChannelPermissionOverwrite[]? permissionOverwrites = null, CancellationToken ct = default);

    /// <summary>
    /// Creates a new channel in a guild.
    /// </summary>
    Task<DiscordChannel?> CreateChannelAsync(ulong guildId, string name, ChannelType type, ulong? parentId = null, ChannelPermissionOverwrite[]? permissionOverwrites = null, CancellationToken ct = default);

    /// <summary>
    /// Modifies a channel.
    /// </summary>
    Task<DiscordChannel?> ModifyChannelAsync(string channelId, string? name = null, int? type = null, string? parentId = null, int? position = null, string? topic = null, bool? nsfw = null, int? bitrate = null, int? userLimit = null, int? rateLimitPerUser = null, CancellationToken ct = default);

    /// <summary>
    /// Modifies a channel.
    /// </summary>
    Task<DiscordChannel?> ModifyChannelAsync(ulong channelId, string? name = null, int? type = null, ulong? parentId = null, int? position = null, string? topic = null, bool? nsfw = null, int? bitrate = null, int? userLimit = null, int? rateLimitPerUser = null, CancellationToken ct = default);

    /// <summary>
    /// Moves several channels in one request. Discord allows only one category change per request (ParentId
    /// ChannelPosition.NoCategory takes a channel out of its category). The reason goes to the audit log.
    /// </summary>
    Task ModifyChannelPositionsAsync(ulong guildId, IEnumerable<ChannelPosition> positions, CancellationToken ct = default, string? reason = null);

    /// <summary>
    /// Moves several roles in one request and returns all of the guild's roles. The reason goes to the audit log.
    /// </summary>
    Task<IReadOnlyList<DiscordRole>> ModifyRolePositionsAsync(ulong guildId, IEnumerable<RolePosition> positions, CancellationToken ct = default, string? reason = null);

    /// <summary>
    /// Deletes a channel.
    /// </summary>
    Task DeleteChannelAsync(string channelId, CancellationToken ct = default);

    /// <summary>
    /// Deletes a channel.
    /// </summary>
    Task DeleteChannelAsync(ulong channelId, CancellationToken ct = default);

    /// <summary>
    /// Sets or updates a channel permission overwrite for a role or member.
    /// </summary>
    Task SetChannelPermissionAsync(string channelId, string targetId, int type, ulong allow, ulong deny, CancellationToken ct = default);

    /// <summary>
    /// Deletes a channel permission overwrite.
    /// </summary>
    Task DeleteChannelPermissionAsync(string channelId, string overwriteId, CancellationToken ct = default);

    /// <summary>
    /// Gets recent messages from a channel (up to 100).
    /// </summary>
    Task<IEnumerable<DiscordMessage>> GetMessagesAsync(string channelId, int limit = 50, string? before = null, string? after = null, CancellationToken ct = default);

    /// <summary>
    /// Gets recent messages from a channel (up to 100).
    /// </summary>
    Task<IEnumerable<DiscordMessage>> GetMessagesAsync(ulong channelId, int limit = 50, ulong? before = null, ulong? after = null, CancellationToken ct = default);

    /// <summary>
    /// Deletes many messages in batches of 100, removing duplicates. Messages older than 2 weeks can't be
    /// bulk deleted: they are left alone and listed in the result.
    /// </summary>
    Task<BulkDeleteResult> BulkDeleteMessagesAsync(string channelId, string[] messageIds, CancellationToken ct = default);
}

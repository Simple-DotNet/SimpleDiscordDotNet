using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Primitives;

namespace SimpleDiscordNet.Context;

/// <summary>
/// The bot operations available through DiscordContext and the entity helpers. They act on Discord with the bot's
/// permissions and include changes, not only reads: sending and deleting messages, creating, changing and deleting
/// channels, changing roles and permission overwrites, timing out, kicking and banning members (one at a time or in
/// bulk), and changing the bot's own user. There are no lifecycle or configuration methods (start, stop, options).
/// </summary>
public interface IDiscordContextOperations
{
    /// <summary>
    /// Sends a simple text message to the specified channel.
    /// </summary>
    Task<DiscordMessage?> SendMessageAsync(string channelId, string content, EmbedBuilder? embed = null, CancellationToken ct = default);
    Task<DiscordMessage?> SendMessageAsync(ulong channelId, string content, EmbedBuilder? embed = null, CancellationToken ct = default);
    Task<DiscordMessage?> SendMessageAsync(DiscordChannel channel, string content, EmbedBuilder? embed = null, CancellationToken ct = default);

    /// <summary>
    /// Sends a message using a MessageBuilder to the specified channel.
    /// </summary>
    Task<DiscordMessage?> SendMessageAsync(string channelId, MessageBuilder builder, CancellationToken ct = default);
    Task<DiscordMessage?> SendMessageAsync(ulong channelId, MessageBuilder builder, CancellationToken ct = default);
    Task<DiscordMessage?> SendMessageAsync(DiscordChannel channel, MessageBuilder builder, CancellationToken ct = default);

    /// <summary>Creates a thread without a starting message.</summary>
    Task<DiscordChannel?> CreateThreadAsync(ulong channelId, string name, bool isPrivate = false, int? autoArchiveMinutes = null, CancellationToken ct = default);

    /// <summary>Starts a thread from a message.</summary>
    Task<DiscordChannel?> CreateThreadFromMessageAsync(ulong channelId, ulong messageId, string name, int? autoArchiveMinutes = null, CancellationToken ct = default);

    /// <summary>Creates a post in a forum or media channel.</summary>
    Task<DiscordMessage?> CreateForumPostAsync(ulong channelId, string title, MessageBuilder message, int? autoArchiveMinutes = null, CancellationToken ct = default);

    /// <summary>Gets a channel's archived threads.</summary>
    Task<IEnumerable<DiscordChannel>> GetArchivedThreadsAsync(ulong channelId, bool isPrivate = false, CancellationToken ct = default);

    /// <summary>Gets a guild's active threads.</summary>
    Task<IEnumerable<DiscordChannel>> GetActiveThreadsAsync(ulong guildId, CancellationToken ct = default);

    /// <summary>Unpins a message.</summary>
    Task UnpinMessageAsync(ulong channelId, ulong messageId, CancellationToken ct = default);

    /// <summary>Forwards a message to another channel.</summary>
    Task<DiscordMessage?> ForwardMessageAsync(ulong toChannelId, ulong fromChannelId, ulong messageId, CancellationToken ct = default);

    /// <summary>Ends a poll early.</summary>
    Task<DiscordMessage?> EndPollAsync(ulong channelId, ulong messageId, CancellationToken ct = default);

    /// <summary>Gets everyone who voted for a poll answer.</summary>
    Task<IEnumerable<DiscordUser>> GetPollVotersAsync(ulong channelId, ulong messageId, int answerId, CancellationToken ct = default);

    /// <summary>Finds members whose username or nickname starts with the query.</summary>
    Task<IEnumerable<DiscordMember>> SearchMembersAsync(ulong guildId, string query, int limit = 100, CancellationToken ct = default);

    /// <summary>Bans many users, removing duplicates and sending batches of 200, Discord's limit per request.</summary>
    Task<BulkBanResult?> BulkBanAsync(ulong guildId, IEnumerable<ulong> userIds, int? deleteMessageSeconds = null, CancellationToken ct = default, string? reason = null);

    /// <summary>Searches a guild's messages.</summary>
    Task<IEnumerable<DiscordMessage>> SearchMessagesAsync(ulong guildId, string content, int limit = 25, CancellationToken ct = default);

    /// <summary>
    /// Sends a message with a single file attachment to the specified channel.
    /// </summary>
    Task<DiscordMessage?> SendAttachmentAsync(string channelId, string content, string fileName, ReadOnlyMemory<byte> data, EmbedBuilder? embed = null, CancellationToken ct = default);
    Task<DiscordMessage?> SendAttachmentAsync(ulong channelId, string content, string fileName, ReadOnlyMemory<byte> data, EmbedBuilder? embed = null, CancellationToken ct = default);
    Task<DiscordMessage?> SendAttachmentAsync(DiscordChannel channel, string content, string fileName, ReadOnlyMemory<byte> data, EmbedBuilder? embed = null, CancellationToken ct = default);

    /// <summary>
    /// Retrieves a guild by its id.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve the guild from cache first (default: true). If false, always fetches from Discord API.</param>
    ValueTask<DiscordGuild?> GetGuildAsync(string guildId, CancellationToken ct = default, bool useCache = true);
    ValueTask<DiscordGuild?> GetGuildAsync(ulong guildId, CancellationToken ct = default, bool useCache = true);

    /// <summary>
    /// Retrieves all channels for a guild.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve channels from cache first (default: true). If false, always fetches from Discord API.</param>
    ValueTask<IEnumerable<DiscordChannel>> GetGuildChannelsAsync(string guildId, CancellationToken ct = default, bool useCache = true);
    ValueTask<IEnumerable<DiscordChannel>> GetGuildChannelsAsync(ulong guildId, CancellationToken ct = default, bool useCache = true);
    ValueTask<IEnumerable<DiscordChannel>> GetGuildChannelsAsync(DiscordGuild guild, CancellationToken ct = default, bool useCache = true);

    /// <summary>
    /// Retrieves all roles for a guild.
    /// </summary>
    /// <param name="useCache">Whether to attempt to retrieve roles from cache first (default: true). If false, always fetches from Discord API.</param>
    ValueTask<IEnumerable<DiscordRole>> GetGuildRolesAsync(string guildId, CancellationToken ct = default, bool useCache = true);
    ValueTask<IEnumerable<DiscordRole>> GetGuildRolesAsync(ulong guildId, CancellationToken ct = default, bool useCache = true);
    ValueTask<IEnumerable<DiscordRole>> GetGuildRolesAsync(DiscordGuild guild, CancellationToken ct = default, bool useCache = true);

    /// <summary>
    /// Lists members of a guild with pagination support.
    /// </summary>
    Task<IEnumerable<DiscordMember>> ListGuildMembersAsync(string guildId, int limit = 1000, string? after = null, CancellationToken ct = default);
    Task<IEnumerable<DiscordMember>> ListGuildMembersAsync(ulong guildId, int limit = 1000, string? after = null, CancellationToken ct = default);
    Task<IEnumerable<DiscordMember>> ListGuildMembersAsync(DiscordGuild guild, int limit = 1000, string? after = null, CancellationToken ct = default);

    /// <summary>
    /// Adds a role to a guild member.
    /// </summary>
    Task AddRoleToMemberAsync(string guildId, string userId, string roleId, CancellationToken ct = default);
    Task AddRoleToMemberAsync(ulong guildId, ulong userId, ulong roleId, CancellationToken ct = default);

    /// <summary>
    /// Removes a role from a guild member.
    /// </summary>
    Task RemoveRoleFromMemberAsync(string guildId, string userId, string roleId, CancellationToken ct = default);
    Task RemoveRoleFromMemberAsync(ulong guildId, ulong userId, ulong roleId, CancellationToken ct = default);

    /// <summary>
    /// Timeouts a guild member for a specified duration.
    /// </summary>
    Task TimeoutMemberAsync(string guildId, string userId, TimeSpan duration, CancellationToken ct = default);
    Task TimeoutMemberAsync(ulong guildId, ulong userId, TimeSpan duration, CancellationToken ct = default);

    /// <summary>
    /// Removes a timeout from a guild member.
    /// </summary>
    Task RemoveTimeoutMemberAsync(string guildId, string userId, CancellationToken ct = default);
    Task RemoveTimeoutMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default);

    /// <summary>
    /// Mutes a guild member in voice channels.
    /// </summary>
    Task MuteMemberAsync(string guildId, string userId, CancellationToken ct = default);
    Task MuteMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default);

    /// <summary>
    /// Unmutes a guild member in voice channels.
    /// </summary>
    Task UnmuteMemberAsync(string guildId, string userId, CancellationToken ct = default);
    Task UnmuteMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default);

    /// <summary>
    /// Kicks a member from the guild.
    /// </summary>
    Task KickMemberAsync(string guildId, string userId, CancellationToken ct = default, string? reason = null);
    Task KickMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default, string? reason = null);

    /// <summary>
    /// Bans a user from the guild.
    /// </summary>
    Task BanMemberAsync(string guildId, string userId, int? deleteMessageDays = null, CancellationToken ct = default, string? reason = null);

    /// <summary>
    /// Sends a direct message to a user by creating a DM channel and sending a message.
    /// </summary>
    Task<DiscordMessage?> SendDMAsync(string userId, string content, EmbedBuilder? embed = null, CancellationToken ct = default);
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
    /// Deletes a message from a channel.
    /// </summary>
    Task DeleteMessageAsync(ulong channelId, ulong messageId, CancellationToken ct = default);

    /// <summary>
    /// Creates a new channel in a guild.
    /// </summary>
    Task<DiscordChannel?> CreateChannelAsync(ulong guildId, string name, ChannelType type, string? parentId = null, ChannelPermissionOverwrite[]? permissionOverwrites = null, CancellationToken ct = default);

    /// <summary>
    /// Deletes a channel.
    /// </summary>
    Task DeleteChannelAsync(ulong channelId, CancellationToken ct = default);

    /// <summary>
    /// Modifies a channel (name, parent category, position, topic, nsfw, etc.).
    /// </summary>
    Task<DiscordChannel?> ModifyChannelAsync(ulong channelId, string? name = null, string? parentId = null, int? position = null, string? topic = null, bool? nsfw = null, int? bitrate = null, int? userLimit = null, int? rateLimitPerUser = null, CancellationToken ct = default);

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
    Task<IEnumerable<DiscordMessage>> GetMessagesAsync(ulong channelId, int limit = 50, ulong? before = null, ulong? after = null, CancellationToken ct = default);

    /// <summary>
    /// Deletes many messages in batches of 100, removing duplicates. Messages older than 2 weeks can't be
    /// bulk deleted: they are left alone and listed in the result.
    /// </summary>
    Task<BulkDeleteResult> BulkDeleteMessagesAsync(string channelId, string[] messageIds, CancellationToken ct = default);
}

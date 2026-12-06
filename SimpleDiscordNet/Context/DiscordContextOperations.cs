using System.Globalization;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Primitives;

namespace SimpleDiscordNet.Context;

/// <summary>
/// A bot's operations for entity helpers and DiscordContext: messaging, reading, and the moderation and channel
/// changes the helpers make (see <see cref="IDiscordContextOperations"/>); no lifecycle or configuration methods.
/// Each bot has one. The entities a bot produces are bound to it (<see cref="Bind"/>), so their helpers act through
/// that bot; DiscordContext.Operations is only the fallback for entities the app builds itself.
/// </summary>
internal sealed class DiscordContextOperations : IDiscordContextOperations
{
    private readonly IDiscordBot _bot;

    public DiscordContextOperations(IDiscordBot bot, EntityCache? cache = null)
    {
        _bot = bot;
        Cache = cache;
    }

    /// <summary>The bot these operations act through.</summary>
    internal IDiscordBot Bot => _bot;

    /// <summary>The bot's cache, for an entity's cached lists (guild.Members, guild.Channels). Null when there is none.</summary>
    internal EntityCache? Cache { get; }

    /// <summary>The bot's own user, for IsCurrentBot.</summary>
    internal DiscordUser? BotUser => (_bot as DiscordBot)?.BotUser;

    /// <summary>
    /// Binds the entities in a value the bot produced (a guild, channel, member, user or message, a list of them, or a
    /// ban) to this bot, so their helpers act through it. Other values are left alone. Returns the value.
    /// </summary>
    internal T Bind<T>(T value)
    {
        BindAny(value);
        return value;
    }

    private void BindAny(object? value)
    {
        switch (value)
        {
            case null:
            case string:
                return;
            case DiscordGuild guild:
                guild.Origin = this;
                return;
            case DiscordChannel channel:
                channel.Origin = this;
                return;
            case DiscordMember member:
                member.Origin = this;
                BindAny(member.User);
                return;
            case DiscordUser user:
                user.Origin = this;
                return;
            case DiscordMessage message:
                // A message acts through its author's bot (a record compares every field, so it carries no binding itself)
                BindAny(message.Author);
                BindAny(message.Mentions);
                return;
            case DiscordBan ban:
                BindAny(ban.user);
                return;
            case System.Collections.IEnumerable items:
                foreach (object? item in items) BindAny(item);
                return;
        }
    }

    public Task<DiscordMessage?> SendMessageAsync(string channelId, string content, EmbedBuilder? embed = null, CancellationToken ct = default)
        => _bot.SendMessageAsync(channelId, content, embed, ct);

    public Task<DiscordMessage?> SendMessageAsync(ulong channelId, string content, EmbedBuilder? embed = null, CancellationToken ct = default)
        => _bot.SendMessageAsync(channelId, content, embed, ct);

    public Task<DiscordMessage?> SendMessageAsync(DiscordChannel channel, string content, EmbedBuilder? embed = null, CancellationToken ct = default)
        => _bot.SendMessageAsync(channel, content, embed, ct);

    public Task<DiscordMessage?> SendMessageAsync(string channelId, MessageBuilder builder, CancellationToken ct = default)
        => _bot.SendMessageAsync(channelId, builder, ct);

    public Task<DiscordMessage?> SendMessageAsync(ulong channelId, MessageBuilder builder, CancellationToken ct = default)
        => _bot.SendMessageAsync(channelId, builder, ct);

    public Task<DiscordMessage?> SendMessageAsync(DiscordChannel channel, MessageBuilder builder, CancellationToken ct = default)
        => _bot.SendMessageAsync(channel, builder, ct);

    public Task<DiscordChannel?> CreateThreadAsync(ulong channelId, string name, bool isPrivate = false, int? autoArchiveMinutes = null, CancellationToken ct = default)
        => _bot.CreateThreadAsync(channelId, name, isPrivate, autoArchiveMinutes, ct);

    public Task<DiscordChannel?> CreateThreadFromMessageAsync(ulong channelId, ulong messageId, string name, int? autoArchiveMinutes = null, CancellationToken ct = default)
        => _bot.CreateThreadFromMessageAsync(channelId, messageId, name, autoArchiveMinutes, ct);

    public Task<DiscordMessage?> CreateForumPostAsync(ulong channelId, string title, MessageBuilder message, int? autoArchiveMinutes = null, CancellationToken ct = default)
        => _bot.CreateForumPostAsync(channelId, title, message, autoArchiveMinutes, ct);

    public Task<IEnumerable<DiscordChannel>> GetArchivedThreadsAsync(ulong channelId, bool isPrivate = false, CancellationToken ct = default)
        => _bot.GetArchivedThreadsAsync(channelId, isPrivate, ct);

    public Task<IEnumerable<DiscordChannel>> GetActiveThreadsAsync(ulong guildId, CancellationToken ct = default)
        => _bot.GetActiveThreadsAsync(guildId, ct);

    public Task UnpinMessageAsync(ulong channelId, ulong messageId, CancellationToken ct = default)
        => _bot.UnpinMessageAsync(channelId, messageId, ct);

    public Task<DiscordMessage?> ForwardMessageAsync(ulong toChannelId, ulong fromChannelId, ulong messageId, CancellationToken ct = default)
        => _bot.ForwardMessageAsync(toChannelId, fromChannelId, messageId, ct);

    public Task<DiscordMessage?> EndPollAsync(ulong channelId, ulong messageId, CancellationToken ct = default)
        => _bot.EndPollAsync(channelId, messageId, ct);

    public Task<IEnumerable<DiscordUser>> GetPollVotersAsync(ulong channelId, ulong messageId, int answerId, CancellationToken ct = default)
        => _bot.GetPollVotersAsync(channelId, messageId, answerId, ct);

    public Task<IEnumerable<DiscordMember>> SearchMembersAsync(ulong guildId, string query, int limit = 100, CancellationToken ct = default)
        => _bot.SearchMembersAsync(guildId, query, limit, ct);

    public Task<BulkBanResult?> BulkBanAsync(ulong guildId, IEnumerable<ulong> userIds, int? deleteMessageSeconds = null, CancellationToken ct = default, string? reason = null)
        => _bot.BulkBanAsync(guildId, userIds, deleteMessageSeconds, ct, reason);

    public Task<IEnumerable<DiscordMessage>> SearchMessagesAsync(ulong guildId, string content, int limit = 25, CancellationToken ct = default)
        => _bot.SearchMessagesAsync(guildId, content, limit, ct);

    public Task<DiscordMessage?> SendAttachmentAsync(string channelId, string content, string fileName, ReadOnlyMemory<byte> data, EmbedBuilder? embed = null, CancellationToken ct = default)
        => _bot.SendAttachmentAsync(channelId, content, fileName, data, embed, ct);

    public Task<DiscordMessage?> SendAttachmentAsync(ulong channelId, string content, string fileName, ReadOnlyMemory<byte> data, EmbedBuilder? embed = null, CancellationToken ct = default)
        => _bot.SendAttachmentAsync(channelId, content, fileName, data, embed, ct);

    public Task<DiscordMessage?> SendAttachmentAsync(DiscordChannel channel, string content, string fileName, ReadOnlyMemory<byte> data, EmbedBuilder? embed = null, CancellationToken ct = default)
        => _bot.SendAttachmentAsync(channel, content, fileName, data, embed, ct);

    public ValueTask<DiscordGuild?> GetGuildAsync(string guildId, CancellationToken ct = default, bool useCache = true)
        => _bot.GetGuildAsync(guildId, ct, useCache);

    public ValueTask<DiscordGuild?> GetGuildAsync(ulong guildId, CancellationToken ct = default, bool useCache = true)
        => _bot.GetGuildAsync(guildId, ct, useCache);

    public ValueTask<IEnumerable<DiscordChannel>> GetGuildChannelsAsync(string guildId, CancellationToken ct = default, bool useCache = true)
        => _bot.GetGuildChannelsAsync(guildId, ct, useCache);

    public ValueTask<IEnumerable<DiscordChannel>> GetGuildChannelsAsync(ulong guildId, CancellationToken ct = default, bool useCache = true)
        => _bot.GetGuildChannelsAsync(guildId, ct, useCache);

    public ValueTask<IEnumerable<DiscordChannel>> GetGuildChannelsAsync(DiscordGuild guild, CancellationToken ct = default, bool useCache = true)
        => _bot.GetGuildChannelsAsync(guild, ct, useCache);

    public ValueTask<IEnumerable<DiscordRole>> GetGuildRolesAsync(string guildId, CancellationToken ct = default, bool useCache = true)
        => _bot.GetGuildRolesAsync(guildId, ct, useCache);

    public ValueTask<IEnumerable<DiscordRole>> GetGuildRolesAsync(ulong guildId, CancellationToken ct = default, bool useCache = true)
        => _bot.GetGuildRolesAsync(guildId, ct, useCache);

    public ValueTask<IEnumerable<DiscordRole>> GetGuildRolesAsync(DiscordGuild guild, CancellationToken ct = default, bool useCache = true)
        => _bot.GetGuildRolesAsync(guild, ct, useCache);

    public Task<IEnumerable<DiscordMember>> ListGuildMembersAsync(string guildId, int limit = 1000, string? after = null, CancellationToken ct = default)
        => _bot.ListGuildMembersAsync(guildId, limit, after, ct);

    public Task<IEnumerable<DiscordMember>> ListGuildMembersAsync(ulong guildId, int limit = 1000, string? after = null, CancellationToken ct = default)
        => _bot.ListGuildMembersAsync(guildId, limit, after, ct);

    public Task<IEnumerable<DiscordMember>> ListGuildMembersAsync(DiscordGuild guild, int limit = 1000, string? after = null, CancellationToken ct = default)
        => _bot.ListGuildMembersAsync(guild, limit, after, ct);

    public Task AddRoleToMemberAsync(string guildId, string userId, string roleId, CancellationToken ct = default)
        => _bot.AddRoleToMemberAsync(guildId, userId, roleId, ct);

    public Task AddRoleToMemberAsync(ulong guildId, ulong userId, ulong roleId, CancellationToken ct = default)
        => _bot.AddRoleToMemberAsync(guildId, userId, roleId, ct);

    public Task RemoveRoleFromMemberAsync(string guildId, string userId, string roleId, CancellationToken ct = default)
        => _bot.RemoveRoleFromMemberAsync(guildId, userId, roleId, ct);

    public Task RemoveRoleFromMemberAsync(ulong guildId, ulong userId, ulong roleId, CancellationToken ct = default)
        => _bot.RemoveRoleFromMemberAsync(guildId, userId, roleId, ct);

    public Task TimeoutMemberAsync(string guildId, string userId, TimeSpan duration, CancellationToken ct = default)
        => _bot.TimeoutMemberAsync(guildId, userId, duration, ct);
    public Task TimeoutMemberAsync(ulong guildId, ulong userId, TimeSpan duration, CancellationToken ct = default)
        => _bot.TimeoutMemberAsync(guildId, userId, duration, ct);

    public Task RemoveTimeoutMemberAsync(string guildId, string userId, CancellationToken ct = default)
        => _bot.RemoveTimeoutMemberAsync(guildId, userId, ct);
    public Task RemoveTimeoutMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default)
        => _bot.RemoveTimeoutMemberAsync(guildId, userId, ct);

    public Task MuteMemberAsync(string guildId, string userId, CancellationToken ct = default)
        => _bot.MuteMemberAsync(guildId, userId, ct);
    public Task MuteMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default)
        => _bot.MuteMemberAsync(guildId, userId, ct);

    public Task UnmuteMemberAsync(string guildId, string userId, CancellationToken ct = default)
        => _bot.UnmuteMemberAsync(guildId, userId, ct);
    public Task UnmuteMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default)
        => _bot.UnmuteMemberAsync(guildId, userId, ct);

    public Task KickMemberAsync(string guildId, string userId, CancellationToken ct = default, string? reason = null)
        => _bot.KickMemberAsync(guildId, userId, ct, reason);
    public Task KickMemberAsync(ulong guildId, ulong userId, CancellationToken ct = default, string? reason = null)
        => _bot.KickMemberAsync(guildId.ToString(CultureInfo.InvariantCulture), userId.ToString(CultureInfo.InvariantCulture), ct, reason);

    public Task BanMemberAsync(string guildId, string userId, int? deleteMessageDays = null, CancellationToken ct = default, string? reason = null)
        => _bot.BanMemberAsync(guildId, userId, deleteMessageDays, ct, reason);

    public Task<DiscordMessage?> SendDMAsync(string userId, string content, EmbedBuilder? embed = null, CancellationToken ct = default)
        => _bot.SendDMAsync(userId, content, embed, ct);

    public Task<DiscordMessage?> SendDMAsync(ulong userId, string content, EmbedBuilder? embed = null, CancellationToken ct = default)
        => _bot.SendDMAsync(userId, content, embed, ct);

    public Task<DiscordUser?> ModifyCurrentUserAsync(string? username = null, string? avatarBase64 = null, CancellationToken ct = default)
        => _bot.ModifyCurrentUserAsync(username, avatarBase64, ct);

    public Task PinMessageAsync(ulong channelId, ulong messageId, CancellationToken ct = default)
        => _bot.PinMessageAsync(channelId, messageId, ct);

    public Task DeleteMessageAsync(ulong channelId, ulong messageId, CancellationToken ct = default)
        => _bot.DeleteMessageAsync(channelId, messageId, ct);

    public Task<DiscordChannel?> CreateChannelAsync(ulong guildId, string name, ChannelType type, string? parentId = null, ChannelPermissionOverwrite[]? permissionOverwrites = null, CancellationToken ct = default)
        => _bot.CreateChannelAsync(guildId.ToString(CultureInfo.InvariantCulture), name, type, parentId, permissionOverwrites, ct);

    public Task DeleteChannelAsync(ulong channelId, CancellationToken ct = default)
        => _bot.DeleteChannelAsync(channelId.ToString(CultureInfo.InvariantCulture), ct);

    public Task<DiscordChannel?> ModifyChannelAsync(ulong channelId, string? name = null, string? parentId = null, int? position = null, string? topic = null, bool? nsfw = null, int? bitrate = null, int? userLimit = null, int? rateLimitPerUser = null, CancellationToken ct = default)
        => _bot.ModifyChannelAsync(channelId.ToString(CultureInfo.InvariantCulture), name, null, parentId, position, topic, nsfw, bitrate, userLimit, rateLimitPerUser, ct);

    public Task SetChannelPermissionAsync(string channelId, string targetId, int type, ulong allow, ulong deny, CancellationToken ct = default)
        => _bot.SetChannelPermissionAsync(channelId, targetId, type, allow, deny, ct);

    public Task DeleteChannelPermissionAsync(string channelId, string overwriteId, CancellationToken ct = default)
        => _bot.DeleteChannelPermissionAsync(channelId, overwriteId, ct);

    public Task<IEnumerable<DiscordMessage>> GetMessagesAsync(string channelId, int limit = 50, string? before = null, string? after = null, CancellationToken ct = default)
        => _bot.GetMessagesAsync(channelId, limit, before, after, ct);

    public Task<IEnumerable<DiscordMessage>> GetMessagesAsync(ulong channelId, int limit = 50, ulong? before = null, ulong? after = null, CancellationToken ct = default)
        => _bot.GetMessagesAsync(channelId, limit, before, after, ct);

    public Task<BulkDeleteResult> BulkDeleteMessagesAsync(string channelId, string[] messageIds, CancellationToken ct = default)
        => _bot.BulkDeleteMessagesAsync(channelId, messageIds, ct);
}

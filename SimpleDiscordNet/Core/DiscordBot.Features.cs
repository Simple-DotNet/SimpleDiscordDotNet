using System.Globalization;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Events;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models.Requests;
using SimpleDiscordNet.Primitives;
using SimpleDiscordNet.Rest;
using SimpleDiscordNet.Sharding;

namespace SimpleDiscordNet;

public sealed partial class DiscordBot
{
    private const int PublicThreadType = 11;
    private const int PrivateThreadType = 12;
    private const int ForwardReferenceType = 1;
    private const int MaxBulkBanUsers = 200;
    private const int MaxBulkDeleteMessages = 100;
    private const int MaxBanDeleteMessageSeconds = 604800; // 7 days
    private const long DiscordEpochMs = 1420070400000; // 2015-01-01T00:00:00Z
    private static readonly TimeSpan MaxBulkDeleteAge = TimeSpan.FromDays(14);
    private const int SearchIndexRetries = 3;

    private string? _applicationId;

    private static string ToId(ulong id) => id.ToString(CultureInfo.InvariantCulture);

    // ---- Threads and forum posts ----

    /// <summary>
    /// Creates a thread in a channel without a starting message.
    /// Example: var thread = await bot.CreateThreadAsync(channelId, "Planning");
    /// </summary>
    /// <param name="channelId">The text or announcement channel</param>
    /// <param name="name">Thread name</param>
    /// <param name="isPrivate">True for a private thread that's invite-only</param>
    /// <param name="autoArchiveMinutes">Minutes of inactivity before archiving: 60, 1440, 4320 or 10080</param>
    public Task<DiscordChannel?> CreateThreadAsync(string channelId, string name, bool isPrivate = false, int? autoArchiveMinutes = null, CancellationToken ct = default)
    {
        StartThreadRequest request = new()
        {
            name = name,
            auto_archive_duration = autoArchiveMinutes,
            type = isPrivate ? PrivateThreadType : PublicThreadType
        };
        return _rest.PostAsync<DiscordChannel>($"/channels/{RestRoute.CheckId(channelId)}/threads", request, ct);
    }

    /// <inheritdoc cref="CreateThreadAsync(string, string, bool, int?, CancellationToken)"/>
    public Task<DiscordChannel?> CreateThreadAsync(ulong channelId, string name, bool isPrivate = false, int? autoArchiveMinutes = null, CancellationToken ct = default)
        => CreateThreadAsync(ToId(channelId), name, isPrivate, autoArchiveMinutes, ct);

    /// <summary>
    /// Starts a thread from an existing message.
    /// Example: var thread = await bot.CreateThreadFromMessageAsync(channelId, messageId, "Discussion");
    /// </summary>
    public Task<DiscordChannel?> CreateThreadFromMessageAsync(string channelId, string messageId, string name, int? autoArchiveMinutes = null, CancellationToken ct = default)
    {
        StartThreadRequest request = new() { name = name, auto_archive_duration = autoArchiveMinutes };
        return _rest.PostAsync<DiscordChannel>($"/channels/{RestRoute.CheckId(channelId)}/messages/{RestRoute.CheckId(messageId)}/threads", request, ct);
    }

    /// <inheritdoc cref="CreateThreadFromMessageAsync(string, string, string, int?, CancellationToken)"/>
    public Task<DiscordChannel?> CreateThreadFromMessageAsync(ulong channelId, ulong messageId, string name, int? autoArchiveMinutes = null, CancellationToken ct = default)
        => CreateThreadFromMessageAsync(ToId(channelId), ToId(messageId), name, autoArchiveMinutes, ct);

    /// <summary>
    /// Creates a post in a forum or media channel. The returned message's ChannelId is the new post's thread.
    /// To apply tags, use MessageBuilder.WithAppliedTags.
    /// Example: await bot.CreateForumPostAsync(forumId, "Patch notes", new MessageBuilder().WithContent("Version 2 is out!"));
    /// </summary>
    public Task<DiscordMessage?> CreateForumPostAsync(string channelId, string title, MessageBuilder message, int? autoArchiveMinutes = null, CancellationToken ct = default)
        => PostForumThreadAsync(RestRoute.CheckId(channelId), title, message.Build(), message.GetFiles(), autoArchiveMinutes, ct);

    /// <inheritdoc cref="CreateForumPostAsync(string, string, MessageBuilder, int?, CancellationToken)"/>
    public Task<DiscordMessage?> CreateForumPostAsync(ulong channelId, string title, MessageBuilder message, int? autoArchiveMinutes = null, CancellationToken ct = default)
        => CreateForumPostAsync(ToId(channelId), title, message, autoArchiveMinutes, ct);

    private async Task<DiscordMessage?> PostForumThreadAsync(string channelId, string title, MessagePayload payload,
        List<(string fileName, ReadOnlyMemory<byte> data)>? files, int? autoArchiveMinutes, CancellationToken ct)
    {
        CreateForumPostRequest request = new()
        {
            name = title,
            auto_archive_duration = autoArchiveMinutes,
            applied_tags = payload.applied_tags,
            message = new ForumThreadMessage
            {
                content = payload.content,
                embeds = payload.embeds,
                components = payload.components,
                allowed_mentions = payload.allowed_mentions,
                attachments = payload.attachments,
                flags = payload.flags
            }
        };

        string route = $"/channels/{RestRoute.CheckId(channelId)}/threads";
        ForumPostResponse? response = files is { Count: > 0 }
            ? await _rest.PostMultipartAsync<ForumPostResponse>(route, request, files, ct).ConfigureAwait(false)
            : await _rest.PostAsync<ForumPostResponse>(route, request, ct).ConfigureAwait(false);
        return ContextOperations.Bind(response?.message);
    }

    /// <summary>
    /// Gets a channel's archived threads.
    /// Example: foreach (var thread in await bot.GetArchivedThreadsAsync(channelId)) { }
    /// </summary>
    /// <param name="channelId">The parent channel</param>
    /// <param name="isPrivate">True for private threads, which requires the Manage Threads permission</param>
    public async Task<IEnumerable<DiscordChannel>> GetArchivedThreadsAsync(string channelId, bool isPrivate = false, CancellationToken ct = default)
    {
        string kind = isPrivate ? "private" : "public";
        ThreadListResponse? response = await _rest.GetAsync<ThreadListResponse>($"/channels/{RestRoute.CheckId(channelId)}/threads/archived/{kind}", ct).ConfigureAwait(false);
        return ContextOperations.Bind(Present(response?.threads));
    }

    /// <summary>
    /// The entries of a reply's list, without nulls; an empty list when the reply had none. The serializer doesn't
    /// enforce the reply models' non-null fields, so a reply's "list": null or a null entry is checked here.
    /// </summary>
    private static T[] Present<T>(T?[]? items) where T : class
    {
        if (items is null) return [];
        List<T> present = new(items.Length);
        foreach (T? item in items)
        {
            if (item is not null) present.Add(item);
        }
        return [.. present];
    }

    /// <inheritdoc cref="GetArchivedThreadsAsync(string, bool, CancellationToken)"/>
    public Task<IEnumerable<DiscordChannel>> GetArchivedThreadsAsync(ulong channelId, bool isPrivate = false, CancellationToken ct = default)
        => GetArchivedThreadsAsync(ToId(channelId), isPrivate, ct);

    /// <summary>
    /// Gets a guild's active threads.
    /// Example: foreach (var thread in await bot.GetActiveThreadsAsync(guildId)) { }
    /// </summary>
    public async Task<IEnumerable<DiscordChannel>> GetActiveThreadsAsync(string guildId, CancellationToken ct = default)
    {
        ThreadListResponse? response = await _rest.GetAsync<ThreadListResponse>($"/guilds/{RestRoute.CheckId(guildId)}/threads/active", ct).ConfigureAwait(false);
        return ContextOperations.Bind(Present(response?.threads));
    }

    /// <inheritdoc cref="GetActiveThreadsAsync(string, CancellationToken)"/>
    public Task<IEnumerable<DiscordChannel>> GetActiveThreadsAsync(ulong guildId, CancellationToken ct = default)
        => GetActiveThreadsAsync(ToId(guildId), ct);

    // ---- Messages ----

    /// <summary>
    /// Unpins a message in a channel. Requires the PinMessages permission.
    /// </summary>
    public Task UnpinMessageAsync(ulong channelId, ulong messageId, CancellationToken ct = default)
        => _rest.UnpinMessageAsync(ToId(channelId), ToId(messageId), ct);

    /// <summary>
    /// Forwards a message to another channel. The bot must be able to read the message.
    /// Example: await bot.ForwardMessageAsync(logChannelId, channelId, messageId);
    /// </summary>
    public Task<DiscordMessage?> ForwardMessageAsync(string toChannelId, string fromChannelId, string messageId, CancellationToken ct = default)
    {
        CreateMessageRequest request = new()
        {
            message_reference = new MessageReference { type = ForwardReferenceType, channel_id = RestRoute.CheckId(fromChannelId), message_id = RestRoute.CheckId(messageId) }
        };
        return _rest.PostAsync<DiscordMessage>($"/channels/{RestRoute.CheckId(toChannelId)}/messages", request, ct);
    }

    /// <inheritdoc cref="ForwardMessageAsync(string, string, string, CancellationToken)"/>
    public Task<DiscordMessage?> ForwardMessageAsync(ulong toChannelId, ulong fromChannelId, ulong messageId, CancellationToken ct = default)
        => ForwardMessageAsync(ToId(toChannelId), ToId(fromChannelId), ToId(messageId), ct);

    /// <summary>
    /// Searches a guild's messages. Needs the Read Message History permission and the Message Content intent.
    /// Discord may return fewer results than the limit.
    /// Example: var results = await bot.SearchMessagesAsync(guildId, "release notes");
    /// </summary>
    /// <param name="guildId">The guild to search</param>
    /// <param name="content">Text to look for</param>
    /// <param name="limit">Maximum results (1-25)</param>
    public async Task<IEnumerable<DiscordMessage>> SearchMessagesAsync(string guildId, string content, int limit = 25, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 25);

        string route = $"/guilds/{RestRoute.CheckId(guildId)}/messages/search?content={Uri.EscapeDataString(content)}&limit={limit}";
        for (int attempt = 0; ; attempt++)
        {
            MessageSearchResponse? response = await _rest.GetAsync<MessageSearchResponse>(route, ct).ConfigureAwait(false);

            // Discord answers without messages while it's still indexing the guild
            if (response?.messages is not null)
            {
                // Each result is an array that holds the matching message
                // A hit that is null or empty, or whose message is null, is skipped
                return ContextOperations.Bind(response.messages.Where(static hit => hit is { Length: > 0 } && hit[0] is not null).Select(static hit => hit[0]).ToArray());
            }

            // A wait that is negative or not a number counts as missing; a long one is kept to the hour a REST wait can be
            if (response?.retry_after is not { } retryAfter || !double.IsFinite(retryAfter) || retryAfter < 0 || attempt == SearchIndexRetries) return [];
            await Task.Delay(SearchRetryDelay(retryAfter), _time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>How long a search waits for Discord to finish indexing: Discord's figure kept between 1 second and the hour a REST wait can be.</summary>
    internal static TimeSpan SearchRetryDelay(double retryAfterSeconds)
        => TimeSpan.FromSeconds(Math.Clamp(retryAfterSeconds, 1, RateLimitBucket.MaxWaitSeconds));

    /// <inheritdoc cref="SearchMessagesAsync(string, string, int, CancellationToken)"/>
    public Task<IEnumerable<DiscordMessage>> SearchMessagesAsync(ulong guildId, string content, int limit = 25, CancellationToken ct = default)
        => SearchMessagesAsync(ToId(guildId), content, limit, ct);

    // ---- Polls ----

    /// <summary>
    /// Ends a poll early and returns the updated message.
    /// Example: await bot.EndPollAsync(channelId, messageId);
    /// </summary>
    public Task<DiscordMessage?> EndPollAsync(string channelId, string messageId, CancellationToken ct = default)
        => _rest.PostAsync<DiscordMessage>($"/channels/{RestRoute.CheckId(channelId)}/polls/{RestRoute.CheckId(messageId)}/expire", EmptyPayload.Instance, ct);

    /// <inheritdoc cref="EndPollAsync(string, string, CancellationToken)"/>
    public Task<DiscordMessage?> EndPollAsync(ulong channelId, ulong messageId, CancellationToken ct = default)
        => EndPollAsync(ToId(channelId), ToId(messageId), ct);

    /// <summary>The most pages of voters read for one answer: 100,000 pages of 100, 10 million voters.</summary>
    internal const int MaxPollVoterPages = 100_000;

    /// <summary>
    /// Gets everyone who voted for a poll answer. Reading stops at a page that ends on the cursor it was asked with (a
    /// well-behaved server always moves on) and after 100,000 pages of 100; what was read until then is returned.
    /// Example: var voters = await bot.GetPollVotersAsync(channelId, messageId, answerId);
    /// </summary>
    public async Task<IEnumerable<DiscordUser>> GetPollVotersAsync(string channelId, string messageId, int answerId, CancellationToken ct = default)
    {
        RestRoute.CheckId(channelId);
        RestRoute.CheckId(messageId);
        const int pageSize = 100;
        List<DiscordUser> all = [];
        ulong? after = null;
        for (int pages = 0; pages < MaxPollVoterPages; pages++)
        {
            string route = $"/channels/{channelId}/polls/{messageId}/answers/{answerId}?limit={pageSize}" + (after is null ? string.Empty : $"&after={after}");
            PollVotersResponse? page = await _rest.GetAsync<PollVotersResponse>(route, ct).ConfigureAwait(false);
            // "users": null or null entries in a reply: what is there is read, and a page without a voter is the end
            if (page?.users is not { } listed) return all;
            DiscordUser[] users = Present(listed);
            if (users.Length > 0 && after is { } cursor && users[^1].Id == cursor)
            {
                _logger.Log(LogLevel.Warning, $"Poll voters of message {messageId}: a page didn't move on from the one before, so reading stopped.");
                return all;
            }

            all.AddRange(ContextOperations.Bind(users));
            if (listed.Length < pageSize || users.Length == 0) return all;
            after = users[^1].Id;
        }
        _logger.Log(LogLevel.Warning, $"Poll voters of message {messageId}: stopped after {MaxPollVoterPages} pages.");
        return all;
    }

    /// <inheritdoc cref="GetPollVotersAsync(string, string, int, CancellationToken)"/>
    public Task<IEnumerable<DiscordUser>> GetPollVotersAsync(ulong channelId, ulong messageId, int answerId, CancellationToken ct = default)
        => GetPollVotersAsync(ToId(channelId), ToId(messageId), answerId, ct);

    // ---- Members ----

    /// <summary>
    /// Finds members whose username or nickname starts with the query.
    /// Example: var members = await bot.SearchMembersAsync(guildId, "sam");
    /// </summary>
    /// <param name="guildId">The guild to search</param>
    /// <param name="query">The start of a username or nickname</param>
    /// <param name="limit">Maximum results (1-1000)</param>
    public async Task<IEnumerable<DiscordMember>> SearchMembersAsync(string guildId, string query, int limit = 100, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 1000);

        string route = $"/guilds/{RestRoute.CheckId(guildId)}/members/search?query={Uri.EscapeDataString(query)}&limit={limit}";
        DiscordMember[] members = await _rest.GetAsync<DiscordMember[]>(route, ct).ConfigureAwait(false) ?? [];
        if (members.Length == 0) return members;

        ulong id = ulong.Parse(guildId, CultureInfo.InvariantCulture);
        DiscordGuild guild = GuildOrStandIn(id);
        foreach (DiscordMember member in members)
            member.Guild = guild;
        return members;
    }

    /// <inheritdoc cref="SearchMembersAsync(string, string, int, CancellationToken)"/>
    public Task<IEnumerable<DiscordMember>> SearchMembersAsync(ulong guildId, string query, int limit = 100, CancellationToken ct = default)
        => SearchMembersAsync(ToId(guildId), query, limit, ct);

    /// <summary>
    /// Bans many users with as few requests as possible. Requires the Ban Members and Manage Guild permissions.
    /// Duplicate IDs are removed, and more than 200 users, Discord's limit per request, are sent in batches of 200
    /// whose results are combined. Batches are sent in order, and an error stops the rest: if earlier batches
    /// already banned users, a <see cref="BulkOperationException{TResult}"/> says who was banned and who wasn't tried.
    /// A batch Discord answers with no result counts as failed.
    /// Example: var result = await bot.BulkBanAsync(guildId, userIds, reason: "Raid");
    /// </summary>
    /// <param name="guildId">The guild</param>
    /// <param name="userIds">Users to ban</param>
    /// <param name="deleteMessageSeconds">How many seconds of their recent messages to delete, up to 604800 (7 days)</param>
    /// <param name="ct">Cancellation token</param>
    /// <param name="reason">Reason shown in the audit log</param>
    public async Task<BulkBanResult?> BulkBanAsync(string guildId, IEnumerable<ulong> userIds, int? deleteMessageSeconds = null, CancellationToken ct = default, string? reason = null)
    {
        RestRoute.CheckId(guildId);
        ArgumentNullException.ThrowIfNull(userIds);
        // Bulk work waits behind calls people are waiting for
        using IDisposable priority = Traffic.UsePriority(RestPriority.Low);
        ulong[] ids = userIds.Distinct().ToArray();
        if (ids.Length == 0)
            throw new ArgumentException("Provide at least one user ID.", nameof(userIds));
        if (deleteMessageSeconds is < 0 or > MaxBanDeleteMessageSeconds)
            throw new ArgumentOutOfRangeException(nameof(deleteMessageSeconds), $"Must be between 0 and {MaxBanDeleteMessageSeconds} (7 days).");

        if (ids.Length <= MaxBulkBanUsers)
            return await PostBulkBanAsync(ids).ConfigureAwait(false);

        List<ulong> banned = [];
        List<ulong> failed = [];
        int sent = 0;
        foreach (ulong[] batch in ids.Chunk(MaxBulkBanUsers))
        {
            BulkBanResult? result;
            try
            {
                result = await PostBulkBanAsync(batch).ConfigureAwait(false);
            }
            catch (Exception ex) when (sent > 0)
            {
                throw new BulkOperationException<BulkBanResult>(
                    $"Bulk ban stopped after {sent} of {ids.Length} users: {ex.Message}",
                    new BulkBanResult { Banned_Users = banned.ToArray(), Failed_Users = failed.ToArray() },
                    ids[sent..], ex);
            }
            sent += batch.Length;

            if (result is null)
            {
                failed.AddRange(batch);
                continue;
            }
            banned.AddRange(result.Banned_Users);
            failed.AddRange(result.Failed_Users);
        }
        return new BulkBanResult { Banned_Users = banned.ToArray(), Failed_Users = failed.ToArray() };

        Task<BulkBanResult?> PostBulkBanAsync(ulong[] batch)
        {
            BulkBanRequest request = new() { user_ids = batch.Select(ToId).ToArray(), delete_message_seconds = deleteMessageSeconds };
            return _rest.PostAsync<BulkBanResult>($"/guilds/{guildId}/bulk-ban", request, ct, reason);
        }
    }

    /// <inheritdoc cref="BulkBanAsync(string, IEnumerable{ulong}, int?, CancellationToken, string?)"/>
    public Task<BulkBanResult?> BulkBanAsync(ulong guildId, IEnumerable<ulong> userIds, int? deleteMessageSeconds = null, CancellationToken ct = default, string? reason = null)
        => BulkBanAsync(ToId(guildId), userIds, deleteMessageSeconds, ct, reason);

    // ---- Application emojis ----

    private async Task<string> GetApplicationIdAsync(CancellationToken ct)
    {
        if (_applicationId is not null) return _applicationId;

        var application = await GetApplicationInfoAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Couldn't read the application's ID from Discord.");
        // It goes into routes, so a reply that isn't an ID (from a custom address, say) is refused here
        _applicationId = RestRoute.CheckId(application.Id);
        Traffic.ApplicationId = ulong.Parse(_applicationId, NumberStyles.None, CultureInfo.InvariantCulture);
        return _applicationId;
    }

    /// <summary>
    /// Gets the emojis owned by your application, which work in every guild the bot is in.
    /// Example: var emojis = await bot.GetApplicationEmojisAsync();
    /// </summary>
    public async Task<IEnumerable<DiscordEmoji>> GetApplicationEmojisAsync(CancellationToken ct = default)
    {
        string applicationId = await GetApplicationIdAsync(ct).ConfigureAwait(false);
        ApplicationEmojiListResponse? response = await _rest.GetAsync<ApplicationEmojiListResponse>($"/applications/{applicationId}/emojis", ct).ConfigureAwait(false);
        return response?.items ?? [];
    }

    /// <summary>
    /// Creates an emoji owned by your application.
    /// Example: await bot.CreateApplicationEmojiAsync("party", "data:image/png;base64,...");
    /// </summary>
    /// <param name="name">Emoji name</param>
    /// <param name="imageBase64">The image, as base64 (PNG, JPEG, GIF, WebP or AVIF; the data URI is built for you) or as a data URI such as "data:image/png;base64,..."</param>
    /// <param name="ct">Cancellation token</param>
    public async Task<DiscordEmoji?> CreateApplicationEmojiAsync(string name, string imageBase64, CancellationToken ct = default)
    {
        string applicationId = await GetApplicationIdAsync(ct).ConfigureAwait(false);
        CreateEmojiRequest request = new() { name = name, image = Core.ImageData.ToDataUri(imageBase64, nameof(imageBase64), emoji: true) };
        DiscordEmoji? created = await _rest.PostAsync<DiscordEmoji>($"/applications/{applicationId}/emojis", request, ct).ConfigureAwait(false);
        Hosting?.EmojisChanged(); // hosted clients see the change at once
        return created;
    }

    /// <summary>
    /// Renames an emoji owned by your application.
    /// Example: await bot.ModifyApplicationEmojiAsync(emojiId, "celebrate");
    /// </summary>
    public async Task<DiscordEmoji?> ModifyApplicationEmojiAsync(string emojiId, string name, CancellationToken ct = default)
    {
        RestRoute.CheckId(emojiId);
        string applicationId = await GetApplicationIdAsync(ct).ConfigureAwait(false);
        ModifyEmojiRequest request = new() { name = name };
        DiscordEmoji? changed = await _rest.PatchAsync<DiscordEmoji>($"/applications/{applicationId}/emojis/{emojiId}", request, ct).ConfigureAwait(false);
        Hosting?.EmojisChanged(); // hosted clients see the change at once
        return changed;
    }

    /// <summary>
    /// Deletes an emoji owned by your application.
    /// Example: await bot.DeleteApplicationEmojiAsync(emojiId);
    /// </summary>
    public async Task DeleteApplicationEmojiAsync(string emojiId, CancellationToken ct = default)
    {
        RestRoute.CheckId(emojiId);
        string applicationId = await GetApplicationIdAsync(ct).ConfigureAwait(false);
        await _rest.DeleteAsync($"/applications/{applicationId}/emojis/{emojiId}", ct).ConfigureAwait(false);
        Hosting?.EmojisChanged(); // hosted clients see the change at once
    }

    // ---- Thread, pin and gateway limit events ----

    private void WireThreadAndPinEvents(GatewayClient gateway)
    {
        gateway.ChannelPinsUpdate += OnChannelPinsUpdate;
        gateway.ThreadMemberUpdate += OnThreadMemberUpdate;
        gateway.ThreadMembersUpdate += OnThreadMembersUpdate;
        gateway.ThreadListSync += OnThreadListSync;
        gateway.GatewayRateLimited += OnGatewayRateLimited;
    }

    private void OnChannelPinsUpdate(object? sender, ChannelPinsUpdateEvent e)
        => DiscordEvents.RaiseChannelPinsUpdated(this, e);

    private void OnThreadMemberUpdate(object? sender, ThreadMemberUpdateEvent e)
        => DiscordEvents.RaiseThreadMemberUpdated(this, e);

    private void OnThreadMembersUpdate(object? sender, ThreadMembersUpdateEvent e)
        => DiscordEvents.RaiseThreadMembersUpdated(this, e);

    private void OnThreadListSync(object? sender, ThreadListSyncEvent e)
    {
        foreach (DiscordChannel thread in e.Threads)
            _cache.UpsertChannel(e.GuildId, thread);

        DiscordEvents.RaiseThreadListSynced(this, e);
    }

    /// <summary>
    /// The library's own member request (the full list it asks for when a guild arrives) would leave the guild's member
    /// list incomplete if it were dropped, so it's sent again after the wait Discord asks for. Only that one: a member
    /// request the app sent itself (SendRawAsync) or a hosted client's is only reported, never repeated as a request
    /// for the whole list. The library's request is the one still waiting for its chunks for that guild.
    /// </summary>
    private void OnGatewayRateLimited(object? sender, GatewayRateLimitedEvent e)
    {
        _logger.Log(LogLevel.Warning, $"Gateway rate limited opcode {e.Opcode}. Retry after {e.RetryAfter.TotalSeconds:F1}s.");
        DiscordEvents.RaiseGatewayRateLimited(this, e);

        if (e.Opcode != GatewayClient.RequestGuildMembersOpcode || e.GuildId is not ulong guildId || sender is not GatewayClient gateway
            || !_pendingMemberChunks.ContainsKey(guildId))
            return;

        // The wait comes from the gateway: kept between 0 and the hour a REST wait can be, so a bad value can't throw or stall
        TimeSpan maxWait = TimeSpan.FromSeconds(RateLimitBucket.MaxWaitSeconds);
        TimeSpan wait = e.RetryAfter < TimeSpan.Zero ? TimeSpan.Zero : e.RetryAfter > maxWait ? maxWait : e.RetryAfter;
        TrackBackgroundTask(async () =>
        {
            await Task.Delay(wait, StopToken).ConfigureAwait(false);
            // Not when the request's wait for chunks ended meanwhile (its chunks came, or it timed out)
            if (!_pendingMemberChunks.TryGetValue(guildId, out int request)) return;
            // Counted once it went out: a request the connection couldn't send isn't a send
            if (await gateway.RequestGuildMembersAsync(ToId(guildId), MemberRequestNonce(request), StopToken).ConfigureAwait(false))
                _stats.OnGatewaySend(guildId);
        }, "member request retry");
    }
}

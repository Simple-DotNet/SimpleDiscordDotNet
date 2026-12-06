using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Models;

namespace SimpleDiscordNet.Events;

/// <summary>
/// Global static event hub for Discord bot events. Consumers can subscribe
/// from any project without holding a DiscordBot instance.
/// </summary>
/// <remarks>
/// <para><b>IMPORTANT — Event handler leak warning:</b></para>
/// <para>All events on this class are <c>static</c>. Subscribing to a static event creates a strong reference
/// from the event delegate to the subscriber, which prevents the subscriber from being garbage collected.
/// If a short-lived object (e.g. a command module, a transient service, or a web request handler)
/// subscribes to any event on this class and does not explicitly unsubscribe, that object will never
/// be collected and the delegate will accumulate on every subscription — causing a memory leak
/// and growing invocation cost over time.</para>
/// <para><b>Consumers MUST unsubscribe their handlers when they are no longer needed.</b>
/// For cleanup scenarios (e.g. host shutdown, DI container disposal), call <see cref="UnsubscribeAll"/>
/// to clear every subscriber from every event.</para>
/// <para>Example correct usage:
/// <code>
/// DiscordEvents.MessageCreated += OnMessageCreated;
/// // ... later, when done:
/// DiscordEvents.MessageCreated -= OnMessageCreated;
/// </code>
/// </para>
/// <para>Each handler is called on its own. A handler that throws doesn't stop the handlers after it or the bot: its
/// exception is raised through <see cref="Error"/> (an Error or Log handler that throws is ignored).</para>
/// </remarks>
public static class DiscordEvents
{
    // ---- Connection and logging ----
    /// <summary>Fired when the bot successfully connects to Discord's gateway.</summary>
    public static event EventHandler? Connected;
    /// <summary>Fired when the bot successfully resumes a gateway session after a disconnect.</summary>
    public static event EventHandler? SessionResumed;
    /// <summary>Fired when the bot disconnects from Discord's gateway.</summary>
    public static event EventHandler<Exception?>? Disconnected;
    /// <summary>Fired when an error occurs in the bot.</summary>
    public static event EventHandler<Exception>? Error;

    /// <summary>Fired when the bot logs a message.</summary>
    public static event EventHandler<LogMessage>? Log;

    internal static void RaiseConnected(object? sender)
        => Raise(Connected, sender);
    internal static void RaiseSessionResumed(object? sender)
        => Raise(SessionResumed, sender);
    internal static void RaiseDisconnected(object? sender, Exception? ex)
        => Raise(Disconnected, sender, ex);

    /// <summary>
    /// Calls each handler on its own. One that throws doesn't stop the handlers after it or the caller (the gateway's
    /// receive loop, the bot's own work after the event): its exception is raised through <see cref="Error"/>.
    /// </summary>
    private static void Raise(EventHandler? handlers, object? sender)
    {
        foreach (EventHandler handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(sender, EventArgs.Empty); }
            catch (Exception ex) { RaiseError(sender, ex); }
        }
    }

    /// <inheritdoc cref="Raise(EventHandler?, object?)"/>
    private static void Raise<T>(EventHandler<T>? handlers, object? sender, T e)
    {
        foreach (EventHandler<T> handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(sender, e); }
            catch (Exception ex) { RaiseError(sender, ex); }
        }
    }

    /// <summary>Calls each Error handler on its own, so one that throws doesn't stop the others or the caller.</summary>
    internal static void RaiseError(object? sender, Exception ex)
    {
        if (Error is not { } handlers) return;
        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try { ((EventHandler<Exception>)handler)(sender, ex); }
            catch { /* An Error handler that fails has nowhere left to report to */ }
        }
    }

    /// <summary>Calls each Log handler on its own, so one that throws doesn't stop the others or the caller.</summary>
    internal static void RaiseLog(object? sender, LogMessage msg)
    {
        if (Log is not { } handlers) return;
        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try { ((EventHandler<LogMessage>)handler)(sender, msg); }
            catch { /* A Log handler that fails has nowhere left to report to */ }
        }
    }

    // ---- Domain events ----
    /// <summary>Fired when the bot joins a guild or receives GUILD_CREATE from Discord.</summary>
    public static event EventHandler<GuildEvent>? GuildAdded;
    /// <summary>Fired when a guild's information is updated.</summary>
    public static event EventHandler<GuildEvent>? GuildUpdated;
    /// <summary>Fired when the bot leaves or is removed from a guild. Event argument is the guild ID.</summary>
    public static event EventHandler<string>? GuildRemoved;
    /// <summary>
    /// Fired when a guild is fully loaded with all members, channels, roles, and emojis.
    /// Only fires when AutoLoadFullGuildData is enabled (default).
    /// </summary>
    public static event EventHandler<GuildEvent>? GuildReady;

    /// <summary>Fired when a channel is created in a guild.</summary>
    public static event EventHandler<ChannelEvent>? ChannelCreated;
    /// <summary>Fired when a channel is updated in a guild.</summary>
    public static event EventHandler<ChannelEvent>? ChannelUpdated;
    /// <summary>Fired when a channel is deleted from a guild.</summary>
    public static event EventHandler<ChannelEvent>? ChannelDeleted;

    /// <summary>Fired when a role is created in a guild.</summary>
    public static event EventHandler<RoleEvent>? RoleCreated;
    /// <summary>Fired when a role is updated in a guild.</summary>
    public static event EventHandler<RoleEvent>? RoleUpdated;
    /// <summary>Fired when a role is deleted from a guild.</summary>
    public static event EventHandler<RoleEvent>? RoleDeleted;

    /// <summary>Fired when a thread is created in a guild.</summary>
    public static event EventHandler<ThreadEvent>? ThreadCreated;
    /// <summary>Fired when a thread is updated in a guild.</summary>
    public static event EventHandler<ThreadEvent>? ThreadUpdated;
    /// <summary>Fired when a thread is deleted from a guild.</summary>
    public static event EventHandler<ThreadEvent>? ThreadDeleted;
    /// <summary>Raised when the bot's own membership of a thread changes.</summary>
    public static event EventHandler<ThreadMemberUpdateEvent>? ThreadMemberUpdated;
    /// <summary>Raised when people are added to or removed from a thread.</summary>
    public static event EventHandler<ThreadMembersUpdateEvent>? ThreadMembersUpdated;
    /// <summary>Raised when the bot gains access to a channel and receives its active threads.</summary>
    public static event EventHandler<ThreadListSyncEvent>? ThreadListSynced;
    /// <summary>Raised when a message is pinned or unpinned.</summary>
    public static event EventHandler<ChannelPinsUpdateEvent>? ChannelPinsUpdated;
    /// <summary>Raised when Discord rejects a gateway request for being too frequent.</summary>
    public static event EventHandler<GatewayRateLimitedEvent>? GatewayRateLimited;

    /// <summary>Fired when a message is created in any channel the bot can see.</summary>
    public static event EventHandler<MessageCreateEvent>? MessageCreated;
    /// <summary>Fired when a message is edited.</summary>
    public static event EventHandler<MessageUpdateEvent>? MessageUpdated;
    /// <summary>Fired when a message is deleted.</summary>
    public static event EventHandler<MessageEvent>? MessageDeleted;
    /// <summary>Fired when multiple messages are deleted at once (bulk delete).</summary>
    public static event EventHandler<MessageEvent>? MessagesBulkDeleted;

    /// <summary>Fired when a reaction is added to a message.</summary>
    public static event EventHandler<ReactionEvent>? ReactionAdded;
    /// <summary>Fired when a reaction is removed from a message.</summary>
    public static event EventHandler<ReactionEvent>? ReactionRemoved;
    /// <summary>Fired when all reactions for a specific emoji are removed from a message.</summary>
    public static event EventHandler<ReactionEvent>? ReactionsClearedForEmoji;
    /// <summary>Fired when all reactions are removed from a message.</summary>
    public static event EventHandler<MessageEvent>? ReactionsCleared;

    /// <summary>Fired when a member joins a guild. Requires GUILD_MEMBERS intent.</summary>
    public static event EventHandler<MemberEvent>? MemberJoined;
    /// <summary>Fired when a member's information is updated (nickname, roles, etc). Requires GUILD_MEMBERS intent.</summary>
    public static event EventHandler<MemberEvent>? MemberUpdated;
    /// <summary>Fired when a member leaves a guild (includes kicks and bans). Requires GUILD_MEMBERS intent.</summary>
    public static event EventHandler<MemberEvent>? MemberLeft;

    /// <summary>Fired when a chunk of guild members is received via REQUEST_GUILD_MEMBERS. Requires GUILD_MEMBERS intent.</summary>
    public static event EventHandler<GuildMembersChunkEvent>? GuildMembersChunk;

    /// <summary>Fired when a member is banned from a guild. Requires GUILD_MODERATION intent.</summary>
    public static event EventHandler<BanEvent>? BanAdded;
    /// <summary>Fired when a member is unbanned from a guild. Requires GUILD_MODERATION intent.</summary>
    public static event EventHandler<BanEvent>? BanRemoved;

    /// <summary>Fired when the bot's user information is updated.</summary>
    public static event EventHandler<BotUserEvent>? BotUserUpdated;

    // Audit logs
    /// <summary>
    /// Fired when a new audit log entry is created in a guild.
    /// Requires GUILD_MODERATION intent.
    /// </summary>
    public static event EventHandler<AuditLogEvent>? AuditLogEntryCreated;

    // Interactions
    /// <summary>Fired when an interaction (slash command, button, select menu, etc) is created.</summary>
    public static event EventHandler<InteractionCreateEvent>? InteractionCreated;

    // Guild emojis
    /// <summary>Fired when a guild's emojis are updated.</summary>
    public static event EventHandler<GuildEmojisUpdateEvent>? GuildEmojisUpdated;

    // Voice
    /// <summary>Fired when a user's voice state changes (joins/leaves/mutes/deafens). Requires GUILD_VOICE_STATES intent.</summary>
    public static event EventHandler<VoiceStateUpdateEvent>? VoiceStateUpdated;

    // Presence
    /// <summary>Fired when a user's presence updates (status, activity, etc). Requires GUILD_PRESENCES intent.</summary>
    public static event EventHandler<PresenceUpdateEvent>? PresenceUpdated;

    // Typing
    /// <summary>Fired when a user starts typing in a channel. Requires GUILD_MESSAGE_TYPING or DM_MESSAGE_TYPING intent.</summary>
    public static event EventHandler<TypingStartEvent>? TypingStarted;

    // Webhooks
    /// <summary>Fired when a channel's webhooks are updated.</summary>
    public static event EventHandler<WebhooksUpdateEvent>? WebhooksUpdated;

    // Invites
    /// <summary>Fired when an invite is created. Requires GUILD_INVITES intent.</summary>
    public static event EventHandler<InviteCreateEvent>? InviteCreated;
    /// <summary>Fired when an invite is deleted. Requires GUILD_INVITES intent.</summary>
    public static event EventHandler<InviteDeleteEvent>? InviteDeleted;
    // Integrations
    /// <summary>Fired when a guild's integrations are updated.</summary>
    public static event EventHandler<GuildIntegrationsUpdateEvent>? GuildIntegrationsUpdated;

    // Direct messages
    /// <summary>Fired when a direct message is received.</summary>
    public static event EventHandler<DirectMessageEvent>? DirectMessageReceived;

    // Auto Moderation
    /// <summary>Fired when an auto-moderation rule is created. Requires AUTO_MODERATION_CONFIGURATION intent.</summary>
    public static event EventHandler<AutoModerationRuleCreatedEvent>? AutoModerationRuleCreated;
    /// <summary>Fired when an auto-moderation rule is updated. Requires AUTO_MODERATION_CONFIGURATION intent.</summary>
    public static event EventHandler<AutoModerationRuleUpdatedEvent>? AutoModerationRuleUpdated;
    /// <summary>Fired when an auto-moderation rule is deleted. Requires AUTO_MODERATION_CONFIGURATION intent.</summary>
    public static event EventHandler<AutoModerationRuleDeletedEvent>? AutoModerationRuleDeleted;
    /// <summary>Fired when an auto-moderation action is executed. Requires AUTO_MODERATION_EXECUTION intent.</summary>
    public static event EventHandler<AutoModerationActionExecutionEvent>? AutoModerationActionExecution;

    // Stage Instance
    /// <summary>Fired when a stage instance is created.</summary>
    public static event EventHandler<StageInstanceCreatedEvent>? StageInstanceCreated;
    /// <summary>Fired when a stage instance is updated.</summary>
    public static event EventHandler<StageInstanceUpdatedEvent>? StageInstanceUpdated;
    /// <summary>Fired when a stage instance is deleted.</summary>
    public static event EventHandler<StageInstanceDeletedEvent>? StageInstanceDeleted;

    // Guild Scheduled Event
    /// <summary>Fired when a guild scheduled event is created.</summary>
    public static event EventHandler<GuildScheduledEventCreatedEvent>? GuildScheduledEventCreated;
    /// <summary>Fired when a guild scheduled event is updated.</summary>
    public static event EventHandler<GuildScheduledEventUpdatedEvent>? GuildScheduledEventUpdated;
    /// <summary>Fired when a guild scheduled event is deleted.</summary>
    public static event EventHandler<GuildScheduledEventDeletedEvent>? GuildScheduledEventDeleted;
    /// <summary>Fired when a user subscribes to a guild scheduled event.</summary>
    public static event EventHandler<GuildScheduledEventUserAddedEvent>? GuildScheduledEventUserAdded;
    /// <summary>Fired when a user unsubscribes from a guild scheduled event.</summary>
    public static event EventHandler<GuildScheduledEventUserRemovedEvent>? GuildScheduledEventUserRemoved;

    // Integration
    /// <summary>Fired when a guild integration is created.</summary>
    public static event EventHandler<IntegrationCreatedEvent>? IntegrationCreated;
    /// <summary>Fired when a guild integration is updated.</summary>
    public static event EventHandler<IntegrationUpdatedEvent>? IntegrationUpdated;
    /// <summary>Fired when a guild integration is deleted.</summary>
    public static event EventHandler<IntegrationDeletedEvent>? IntegrationDeleted;

    // Voice Server
    /// <summary>Fired when a voice server is updated for a guild.</summary>
    public static event EventHandler<VoiceServerUpdateEvent>? VoiceServerUpdated;

    // Guild Join Request
    /// <summary>Fired when a guild join request is created.</summary>
    public static event EventHandler<GuildJoinRequestCreatedEvent>? GuildJoinRequestCreated;
    /// <summary>Fired when a guild join request is updated.</summary>
    public static event EventHandler<GuildJoinRequestUpdatedEvent>? GuildJoinRequestUpdated;
    /// <summary>Fired when a guild join request is deleted.</summary>
    public static event EventHandler<GuildJoinRequestDeletedEvent>? GuildJoinRequestDeleted;

    // Poll Vote
    /// <summary>Fired when a vote is added to a poll.</summary>
    public static event EventHandler<PollVoteAddedEvent>? PollVoteAdded;
    /// <summary>Fired when a vote is removed from a poll.</summary>
    public static event EventHandler<PollVoteRemovedEvent>? PollVoteRemoved;

    // Each handler runs on its own: one that throws is raised through Error, and the handlers after it still run
    internal static void RaiseGuildAdded(object? sender, GuildEvent e) => Raise(GuildAdded, sender, e);
    internal static void RaiseGuildUpdated(object? sender, GuildEvent e) => Raise(GuildUpdated, sender, e);
    internal static void RaiseGuildRemoved(object? sender, string id) => Raise(GuildRemoved, sender, id);
    internal static void RaiseGuildReady(object? sender, GuildEvent e) => Raise(GuildReady, sender, e);

    internal static void RaiseChannelCreated(object? sender, ChannelEvent e) => Raise(ChannelCreated, sender, e);
    internal static void RaiseChannelUpdated(object? sender, ChannelEvent e) => Raise(ChannelUpdated, sender, e);
    internal static void RaiseChannelDeleted(object? sender, ChannelEvent e) => Raise(ChannelDeleted, sender, e);

    internal static void RaiseRoleCreated(object? sender, RoleEvent e) => Raise(RoleCreated, sender, e);
    internal static void RaiseRoleUpdated(object? sender, RoleEvent e) => Raise(RoleUpdated, sender, e);
    internal static void RaiseRoleDeleted(object? sender, RoleEvent e) => Raise(RoleDeleted, sender, e);

    internal static void RaiseThreadCreated(object? sender, ThreadEvent e) => Raise(ThreadCreated, sender, e);
    internal static void RaiseThreadUpdated(object? sender, ThreadEvent e) => Raise(ThreadUpdated, sender, e);
    internal static void RaiseThreadDeleted(object? sender, ThreadEvent e) => Raise(ThreadDeleted, sender, e);
    internal static void RaiseThreadMemberUpdated(object? sender, ThreadMemberUpdateEvent e) => Raise(ThreadMemberUpdated, sender, e);
    internal static void RaiseThreadMembersUpdated(object? sender, ThreadMembersUpdateEvent e) => Raise(ThreadMembersUpdated, sender, e);
    internal static void RaiseThreadListSynced(object? sender, ThreadListSyncEvent e) => Raise(ThreadListSynced, sender, e);
    internal static void RaiseChannelPinsUpdated(object? sender, ChannelPinsUpdateEvent e) => Raise(ChannelPinsUpdated, sender, e);
    internal static void RaiseGatewayRateLimited(object? sender, GatewayRateLimitedEvent e) => Raise(GatewayRateLimited, sender, e);

    internal static void RaiseMessageCreated(object? sender, MessageCreateEvent e) => Raise(MessageCreated, sender, e);
    internal static void RaiseMessageUpdated(object? sender, MessageUpdateEvent e) => Raise(MessageUpdated, sender, e);
    internal static void RaiseMessageDeleted(object? sender, MessageEvent e) => Raise(MessageDeleted, sender, e);
    internal static void RaiseMessagesBulkDeleted(object? sender, MessageEvent e) => Raise(MessagesBulkDeleted, sender, e);

    internal static void RaiseReactionAdded(object? sender, ReactionEvent e) => Raise(ReactionAdded, sender, e);
    internal static void RaiseReactionRemoved(object? sender, ReactionEvent e) => Raise(ReactionRemoved, sender, e);
    internal static void RaiseReactionsClearedForEmoji(object? sender, ReactionEvent e) => Raise(ReactionsClearedForEmoji, sender, e);
    internal static void RaiseReactionsCleared(object? sender, MessageEvent e) => Raise(ReactionsCleared, sender, e);

    internal static void RaiseMemberJoined(object? sender, MemberEvent e) => Raise(MemberJoined, sender, e);
    internal static void RaiseMemberUpdated(object? sender, MemberEvent e) => Raise(MemberUpdated, sender, e);
    internal static void RaiseMemberLeft(object? sender, MemberEvent e) => Raise(MemberLeft, sender, e);

    internal static void RaiseGuildMembersChunk(object? sender, GuildMembersChunkEvent e) => Raise(GuildMembersChunk, sender, e);

    internal static void RaiseBanAdded(object? sender, BanEvent e) => Raise(BanAdded, sender, e);
    internal static void RaiseBanRemoved(object? sender, BanEvent e) => Raise(BanRemoved, sender, e);

    internal static void RaiseBotUserUpdated(object? sender, BotUserEvent e) => Raise(BotUserUpdated, sender, e);

    internal static void RaiseAuditLogEntryCreated(object? sender, AuditLogEvent e) => Raise(AuditLogEntryCreated, sender, e);

    internal static void RaiseInteractionCreated(object? sender, InteractionCreateEvent e) => Raise(InteractionCreated, sender, e);
    internal static void RaiseGuildEmojisUpdated(object? sender, GuildEmojisUpdateEvent e) => Raise(GuildEmojisUpdated, sender, e);
    internal static void RaiseVoiceStateUpdated(object? sender, VoiceStateUpdateEvent e) => Raise(VoiceStateUpdated, sender, e);
    internal static void RaisePresenceUpdated(object? sender, PresenceUpdateEvent e) => Raise(PresenceUpdated, sender, e);
    internal static void RaiseTypingStarted(object? sender, TypingStartEvent e) => Raise(TypingStarted, sender, e);
    internal static void RaiseWebhooksUpdated(object? sender, WebhooksUpdateEvent e) => Raise(WebhooksUpdated, sender, e);
    internal static void RaiseInviteCreated(object? sender, InviteCreateEvent e) => Raise(InviteCreated, sender, e);
    internal static void RaiseInviteDeleted(object? sender, InviteDeleteEvent e) => Raise(InviteDeleted, sender, e);
    internal static void RaiseGuildIntegrationsUpdated(object? sender, GuildIntegrationsUpdateEvent e) => Raise(GuildIntegrationsUpdated, sender, e);

    internal static void RaiseDirectMessageReceived(object? sender, DirectMessageEvent e) => Raise(DirectMessageReceived, sender, e);

    internal static void RaiseAutoModerationRuleCreated(object? sender, AutoModerationRuleCreatedEvent e) => Raise(AutoModerationRuleCreated, sender, e);
    internal static void RaiseAutoModerationRuleUpdated(object? sender, AutoModerationRuleUpdatedEvent e) => Raise(AutoModerationRuleUpdated, sender, e);
    internal static void RaiseAutoModerationRuleDeleted(object? sender, AutoModerationRuleDeletedEvent e) => Raise(AutoModerationRuleDeleted, sender, e);
    internal static void RaiseAutoModerationActionExecution(object? sender, AutoModerationActionExecutionEvent e) => Raise(AutoModerationActionExecution, sender, e);

    internal static void RaiseStageInstanceCreated(object? sender, StageInstanceCreatedEvent e) => Raise(StageInstanceCreated, sender, e);
    internal static void RaiseStageInstanceUpdated(object? sender, StageInstanceUpdatedEvent e) => Raise(StageInstanceUpdated, sender, e);
    internal static void RaiseStageInstanceDeleted(object? sender, StageInstanceDeletedEvent e) => Raise(StageInstanceDeleted, sender, e);

    internal static void RaiseGuildScheduledEventCreated(object? sender, GuildScheduledEventCreatedEvent e) => Raise(GuildScheduledEventCreated, sender, e);
    internal static void RaiseGuildScheduledEventUpdated(object? sender, GuildScheduledEventUpdatedEvent e) => Raise(GuildScheduledEventUpdated, sender, e);
    internal static void RaiseGuildScheduledEventDeleted(object? sender, GuildScheduledEventDeletedEvent e) => Raise(GuildScheduledEventDeleted, sender, e);
    internal static void RaiseGuildScheduledEventUserAdded(object? sender, GuildScheduledEventUserAddedEvent e) => Raise(GuildScheduledEventUserAdded, sender, e);
    internal static void RaiseGuildScheduledEventUserRemoved(object? sender, GuildScheduledEventUserRemovedEvent e) => Raise(GuildScheduledEventUserRemoved, sender, e);

    internal static void RaiseIntegrationCreated(object? sender, IntegrationCreatedEvent e) => Raise(IntegrationCreated, sender, e);
    internal static void RaiseIntegrationUpdated(object? sender, IntegrationUpdatedEvent e) => Raise(IntegrationUpdated, sender, e);
    internal static void RaiseIntegrationDeleted(object? sender, IntegrationDeletedEvent e) => Raise(IntegrationDeleted, sender, e);

    internal static void RaiseVoiceServerUpdated(object? sender, VoiceServerUpdateEvent e) => Raise(VoiceServerUpdated, sender, e);

    internal static void RaiseGuildJoinRequestCreated(object? sender, GuildJoinRequestCreatedEvent e) => Raise(GuildJoinRequestCreated, sender, e);
    internal static void RaiseGuildJoinRequestUpdated(object? sender, GuildJoinRequestUpdatedEvent e) => Raise(GuildJoinRequestUpdated, sender, e);
    internal static void RaiseGuildJoinRequestDeleted(object? sender, GuildJoinRequestDeletedEvent e) => Raise(GuildJoinRequestDeleted, sender, e);

    internal static void RaisePollVoteAdded(object? sender, PollVoteAddedEvent e) => Raise(PollVoteAdded, sender, e);
    internal static void RaisePollVoteRemoved(object? sender, PollVoteRemovedEvent e) => Raise(PollVoteRemoved, sender, e);

    /// <summary>
    /// Clears every subscriber from every static event on this class.
    /// Use this only during controlled shutdown or DI container disposal
    /// to break strong references that would otherwise prevent GC.
    /// </summary>
    /// <remarks>
    /// After calling this method, no further invocations will reach any subscriber.
    /// Any code that needs events after this call MUST re-subscribe.
    /// Handlers from attributes such as [OnMemberJoined] stay connected.
    /// </remarks>
    public static void UnsubscribeAll()
    {
        Connected = null;
        SessionResumed = null;
        Disconnected = null;
        Error = null;
        Log = null;
        GuildAdded = null;
        GuildUpdated = null;
        GuildRemoved = null;
        GuildReady = null;
        ChannelCreated = null;
        ChannelUpdated = null;
        ChannelDeleted = null;
        RoleCreated = null;
        RoleUpdated = null;
        RoleDeleted = null;
        ThreadCreated = null;
        ThreadUpdated = null;
        ThreadDeleted = null;
        ThreadMemberUpdated = null;
        ThreadMembersUpdated = null;
        ThreadListSynced = null;
        ChannelPinsUpdated = null;
        GatewayRateLimited = null;
        MessageCreated = null;
        MessageUpdated = null;
        MessageDeleted = null;
        MessagesBulkDeleted = null;
        ReactionAdded = null;
        ReactionRemoved = null;
        ReactionsClearedForEmoji = null;
        ReactionsCleared = null;
        MemberJoined = null;
        MemberUpdated = null;
        MemberLeft = null;
        GuildMembersChunk = null;
        BanAdded = null;
        BanRemoved = null;
        BotUserUpdated = null;
        AuditLogEntryCreated = null;
        InteractionCreated = null;
        GuildEmojisUpdated = null;
        VoiceStateUpdated = null;
        PresenceUpdated = null;
        TypingStarted = null;
        WebhooksUpdated = null;
        InviteCreated = null;
        InviteDeleted = null;
        GuildIntegrationsUpdated = null;
        DirectMessageReceived = null;
        AutoModerationRuleCreated = null;
        AutoModerationRuleUpdated = null;
        AutoModerationRuleDeleted = null;
        AutoModerationActionExecution = null;
        StageInstanceCreated = null;
        StageInstanceUpdated = null;
        StageInstanceDeleted = null;
        GuildScheduledEventCreated = null;
        GuildScheduledEventUpdated = null;
        GuildScheduledEventDeleted = null;
        GuildScheduledEventUserAdded = null;
        GuildScheduledEventUserRemoved = null;
        IntegrationCreated = null;
        IntegrationUpdated = null;
        IntegrationDeleted = null;
        VoiceServerUpdated = null;
        GuildJoinRequestCreated = null;
        GuildJoinRequestUpdated = null;
        GuildJoinRequestDeleted = null;
        PollVoteAdded = null;
        PollVoteRemoved = null;

        Commands.GeneratedEvents.Restore();
    }
}

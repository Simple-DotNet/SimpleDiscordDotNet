namespace SimpleDiscordNet.Commands;

/// <summary>
/// Runs a method when a <see cref="Events.DiscordEvents"/> event fires. The method takes the event's data
/// as its only parameter, or no parameters. It runs off the gateway's receive loop, so it can safely be slow.
/// There are shorter attributes for common events, such as [OnMemberJoined].
/// The handler connects to the process-wide <see cref="Events.DiscordEvents"/>, so it runs for the events of every bot
/// in the process, each with that bot's own handler class instance and services. It is not limited to the bot that
/// loaded the assembly, so a plugin's [On...] handler also sees the events of other bots in the same process. Events
/// only the app that owns a bot may see are different: see <see cref="OwnerEventAttribute"/>.
/// Example: [OnEvent(nameof(DiscordEvents.PollVoteAdded))]
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class OnEventAttribute(string eventName) : EventAttribute(eventName);

/// <summary>
/// The base of [OnEvent] and its shortcuts such as [OnMemberJoined]. Only this library defines them: the source
/// generator reads the event from [OnEvent]'s argument, and from a shortcut's name.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public abstract class EventAttribute : Attribute
{
    private protected EventAttribute(string eventName) => EventName = eventName;

    /// <summary>The name of the event on DiscordEvents.</summary>
    public string EventName { get; }
}

// Each shortcut is named On + the event's name, which is how the source generator finds its event.

/// <summary>Runs when the bot connects.</summary>
public sealed class OnConnectedAttribute() : EventAttribute(nameof(Events.DiscordEvents.Connected));

/// <summary>Runs when the bot loses its connection. The library reconnects by itself.</summary>
public sealed class OnDisconnectedAttribute() : EventAttribute(nameof(Events.DiscordEvents.Disconnected));

/// <summary>Runs when the bot picks up its session again after a brief disconnect.</summary>
public sealed class OnSessionResumedAttribute() : EventAttribute(nameof(Events.DiscordEvents.SessionResumed));

/// <summary>Runs when something goes wrong in the library or in an event handler.</summary>
public sealed class OnErrorAttribute() : EventAttribute(nameof(Events.DiscordEvents.Error));

/// <summary>Runs when a guild's data has finished loading.</summary>
public sealed class OnGuildReadyAttribute() : EventAttribute(nameof(Events.DiscordEvents.GuildReady));

/// <summary>Runs when the bot joins a guild.</summary>
public sealed class OnGuildAddedAttribute() : EventAttribute(nameof(Events.DiscordEvents.GuildAdded));

/// <summary>Runs when a guild's settings change.</summary>
public sealed class OnGuildUpdatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.GuildUpdated));

/// <summary>Runs when the bot leaves a guild. The method receives the guild's ID as a string.</summary>
public sealed class OnGuildRemovedAttribute() : EventAttribute(nameof(Events.DiscordEvents.GuildRemoved));

/// <summary>Runs when a guild's emojis change.</summary>
public sealed class OnGuildEmojisUpdatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.GuildEmojisUpdated));

/// <summary>Runs when a channel is created.</summary>
public sealed class OnChannelCreatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.ChannelCreated));

/// <summary>Runs when a channel changes.</summary>
public sealed class OnChannelUpdatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.ChannelUpdated));

/// <summary>Runs when a channel is deleted.</summary>
public sealed class OnChannelDeletedAttribute() : EventAttribute(nameof(Events.DiscordEvents.ChannelDeleted));

/// <summary>Runs when a message is pinned or unpinned.</summary>
public sealed class OnChannelPinsUpdatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.ChannelPinsUpdated));

/// <summary>Runs when a role is created.</summary>
public sealed class OnRoleCreatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.RoleCreated));

/// <summary>Runs when a role changes.</summary>
public sealed class OnRoleUpdatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.RoleUpdated));

/// <summary>Runs when a role is deleted.</summary>
public sealed class OnRoleDeletedAttribute() : EventAttribute(nameof(Events.DiscordEvents.RoleDeleted));

/// <summary>Runs when a thread is created.</summary>
public sealed class OnThreadCreatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.ThreadCreated));

/// <summary>Runs when a thread changes, such as being archived.</summary>
public sealed class OnThreadUpdatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.ThreadUpdated));

/// <summary>Runs when a thread is deleted.</summary>
public sealed class OnThreadDeletedAttribute() : EventAttribute(nameof(Events.DiscordEvents.ThreadDeleted));

/// <summary>Runs when people join or leave a thread.</summary>
public sealed class OnThreadMembersUpdatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.ThreadMembersUpdated));

/// <summary>Runs when a user is banned.</summary>
public sealed class OnBanAddedAttribute() : EventAttribute(nameof(Events.DiscordEvents.BanAdded));

/// <summary>Runs when a user is unbanned.</summary>
public sealed class OnBanRemovedAttribute() : EventAttribute(nameof(Events.DiscordEvents.BanRemoved));

/// <summary>Runs when a new audit log entry appears.</summary>
public sealed class OnAuditLogEntryCreatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.AuditLogEntryCreated));

/// <summary>Runs when AutoMod takes action.</summary>
public sealed class OnAutoModerationActionExecutionAttribute() : EventAttribute(nameof(Events.DiscordEvents.AutoModerationActionExecution));

/// <summary>Runs when someone joins, leaves or changes state in a voice channel.</summary>
public sealed class OnVoiceStateUpdatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.VoiceStateUpdated));

/// <summary>Runs when someone's online status or activity changes.</summary>
public sealed class OnPresenceUpdatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.PresenceUpdated));

/// <summary>Runs when someone starts typing.</summary>
public sealed class OnTypingStartedAttribute() : EventAttribute(nameof(Events.DiscordEvents.TypingStarted));

/// <summary>Runs when someone votes on a poll.</summary>
public sealed class OnPollVoteAddedAttribute() : EventAttribute(nameof(Events.DiscordEvents.PollVoteAdded));

/// <summary>Runs when someone removes their poll vote.</summary>
public sealed class OnPollVoteRemovedAttribute() : EventAttribute(nameof(Events.DiscordEvents.PollVoteRemoved));

/// <summary>Runs when an invite is created.</summary>
public sealed class OnInviteCreatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.InviteCreated));

/// <summary>Runs when an invite is deleted.</summary>
public sealed class OnInviteDeletedAttribute() : EventAttribute(nameof(Events.DiscordEvents.InviteDeleted));

/// <summary>Runs when a scheduled event is created.</summary>
public sealed class OnGuildScheduledEventCreatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.GuildScheduledEventCreated));

/// <summary>Runs when a scheduled event changes.</summary>
public sealed class OnGuildScheduledEventUpdatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.GuildScheduledEventUpdated));

/// <summary>Runs when a scheduled event is deleted.</summary>
public sealed class OnGuildScheduledEventDeletedAttribute() : EventAttribute(nameof(Events.DiscordEvents.GuildScheduledEventDeleted));

/// <summary>Runs when a message is sent.</summary>
public sealed class OnMessageCreatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.MessageCreated));

/// <summary>Runs when a message is edited.</summary>
public sealed class OnMessageUpdatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.MessageUpdated));

/// <summary>Runs when a message is deleted.</summary>
public sealed class OnMessageDeletedAttribute() : EventAttribute(nameof(Events.DiscordEvents.MessageDeleted));

/// <summary>Runs when many messages are deleted at once.</summary>
public sealed class OnMessagesBulkDeletedAttribute() : EventAttribute(nameof(Events.DiscordEvents.MessagesBulkDeleted));

/// <summary>Runs when someone sends the bot a direct message.</summary>
public sealed class OnDirectMessageAttribute() : EventAttribute(nameof(Events.DiscordEvents.DirectMessageReceived));

/// <summary>Runs when a member joins a guild.</summary>
public sealed class OnMemberJoinedAttribute() : EventAttribute(nameof(Events.DiscordEvents.MemberJoined));

/// <summary>Runs when a member leaves a guild.</summary>
public sealed class OnMemberLeftAttribute() : EventAttribute(nameof(Events.DiscordEvents.MemberLeft));

/// <summary>Runs when a member changes.</summary>
public sealed class OnMemberUpdatedAttribute() : EventAttribute(nameof(Events.DiscordEvents.MemberUpdated));

/// <summary>Runs when a reaction is added.</summary>
public sealed class OnReactionAddedAttribute() : EventAttribute(nameof(Events.DiscordEvents.ReactionAdded));

/// <summary>Runs when a reaction is removed.</summary>
public sealed class OnReactionRemovedAttribute() : EventAttribute(nameof(Events.DiscordEvents.ReactionRemoved));

/// <summary>
/// Handles every exception from a command, button or modal handler, in place of the default error message.
/// The method takes an InteractionContext and an Exception. Use it once per assembly.
/// A bot uses the newest one it may: one in the app's own assembly or an assembly it trusts (builder.TrustAssembly)
/// handles every handler's errors; one in any other assembly, such as code loaded later, handles only the errors of
/// handlers from that same assembly. All bots in the process share them, so check ctx.ApplicationId or ctx.GuildId if
/// bots need different answers.
/// If the handler had already answered before it threw, ctx.RespondAsync sends nothing; use ctx.FollowupAsync then.
/// Example: [OnCommandError] public Task OnError(InteractionContext ctx, Exception ex) => ctx.RespondAsync("Sorry!");
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class OnCommandErrorAttribute : Attribute;

/// <summary>
/// Adds a command that lists the [SlashCommand] commands of the assembly this attribute is on, shown only to the user
/// who runs it. The list is made when that assembly is compiled, so commands mapped in code (bot.MapCommand and the
/// like) and the commands of other assemblies, such as a plugin's, are not in it.
/// The list leaves out [RequireOwner] commands, and [ServerList] commands where the server isn't in one of their lists
/// (in DMs, every [ServerList] command). If the app has a command of its own with the help command's name, no help
/// command is added.
/// Example: [assembly: GenerateHelp(Title = "My Bot Commands")]
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class GenerateHelpAttribute : Attribute
{
    /// <summary>The command's name. Defaults to help.</summary>
    public string Name { get; set; } = "help";

    /// <summary>The command's description.</summary>
    public string Description { get; set; } = "List the bot's commands";

    /// <summary>The title of the list.</summary>
    public string Title { get; set; } = "Commands";
}

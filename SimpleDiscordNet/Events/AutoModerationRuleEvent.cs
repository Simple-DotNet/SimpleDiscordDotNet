using SimpleDiscordNet.Entities;

namespace SimpleDiscordNet.Events;

/// <summary>
/// Gateway payload for AUTO_MODERATION_RULE_CREATE dispatch.
/// </summary>
public sealed record AutoModerationRuleCreatedEvent
{
    /// <summary>The guild ID where the rule was created.</summary>
    public required ulong GuildId { get; init; }
    
    /// <summary>The ID of the auto moderation rule.</summary>
    public required ulong RuleId { get; init; }
    
    /// <summary>
    /// The rule as Discord sent it. The rule's name, ID, guild, creator, event and trigger types, enabled flag and exempt
    /// roles and channels are filled; its actions and trigger settings are not part of <see cref="DiscordAutoModerationRule"/>.
    /// Null when the payload could not be read as a rule.
    /// </summary>
    public DiscordAutoModerationRule? Rule { get; init; }
}

/// <summary>
/// Gateway payload for AUTO_MODERATION_RULE_UPDATE dispatch.
/// </summary>
public sealed record AutoModerationRuleUpdatedEvent
{
    /// <summary>The guild ID where the rule was updated.</summary>
    public required ulong GuildId { get; init; }
    
    /// <summary>The ID of the auto moderation rule.</summary>
    public required ulong RuleId { get; init; }
    
    /// <summary>
    /// The rule after the change, as Discord sent it (see <see cref="AutoModerationRuleCreatedEvent.Rule"/> for what is
    /// filled). Null when the payload could not be read as a rule.
    /// </summary>
    public DiscordAutoModerationRule? Rule { get; init; }
}

/// <summary>
/// Gateway payload for AUTO_MODERATION_RULE_DELETE dispatch.
/// </summary>
public sealed record AutoModerationRuleDeletedEvent
{
    /// <summary>The guild ID where the rule was deleted.</summary>
    public required ulong GuildId { get; init; }
    
    /// <summary>The ID of the auto moderation rule.</summary>
    public required ulong RuleId { get; init; }
    
    /// <summary>
    /// The rule that was deleted, as Discord sent it (see <see cref="AutoModerationRuleCreatedEvent.Rule"/> for what is
    /// filled). Null when the payload could not be read as a rule.
    /// </summary>
    public DiscordAutoModerationRule? Rule { get; init; }
}

/// <summary>
/// Gateway payload for AUTO_MODERATION_ACTION_EXECUTION dispatch.
/// </summary>
public sealed record AutoModerationActionExecutionEvent
{
    /// <summary>The guild ID where the action was executed.</summary>
    public required ulong GuildId { get; init; }
    
    /// <summary>The ID of the auto moderation rule that triggered the action.</summary>
    public required ulong RuleId { get; init; }
    
    /// <summary>The action that was executed. Null when Discord sent none.</summary>
    public AutoModerationAction? Action { get; init; }
    
    /// <summary>The ID of the user who triggered the action.</summary>
    public required ulong UserId { get; init; }
    
    /// <summary>
    /// The ID of the channel where the content was posted. Null when Discord sent none (it is optional in the payload).
    /// </summary>
    public ulong? ChannelId { get; init; }
    
    /// <summary>The ID of the message that triggered the action. Null when the message was blocked or the content was not part of a message.</summary>
    public ulong? MessageId { get; init; }

    /// <summary>The trigger type of the rule that fired (Discord's trigger_type number), or null when Discord sent none.</summary>
    public int? RuleTriggerType { get; init; }

    /// <summary>The ID of the system alert message posted by the action. Null unless the action sent an alert message.</summary>
    public ulong? AlertSystemMessageId { get; init; }

    /// <summary>The user-generated text that triggered the rule. Discord documents that it requires the message content intent.</summary>
    public string? Content { get; init; }

    /// <summary>The word or phrase from the rule that matched, or null when none did.</summary>
    public string? MatchedKeyword { get; init; }

    /// <summary>The part of <see cref="Content"/> that matched. Discord documents that it requires the message content intent.</summary>
    public string? MatchedContent { get; init; }
}

/// <summary>
/// An auto moderation action as Discord sends it in AUTO_MODERATION_ACTION_EXECUTION.
/// </summary>
public sealed record AutoModerationAction
{
    /// <summary>Discord's action type: 1 block message, 2 send alert message, 3 timeout, 4 block member interaction.</summary>
    public required int Type { get; init; }

    /// <summary>For a send-alert-message action, the channel the alert goes to. Null for the other types.</summary>
    public ulong? ChannelId { get; init; }

    /// <summary>For a timeout action, the length of the timeout in seconds. Null for the other types.</summary>
    public int? DurationSeconds { get; init; }

    /// <summary>For a block-message action, the text shown to the member when a message is blocked, if the rule has one.</summary>
    public string? CustomMessage { get; init; }
}
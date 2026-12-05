namespace SimpleDiscordNet.Messaging;

/// <summary>What happens to a new line when a channel's queue already holds MaxWaitingLines.</summary>
public enum QueueFullAction
{
    /// <summary>The new line is refused: EnqueueMessage returns false. The default.</summary>
    Refuse,

    /// <summary>The oldest waiting line is dropped to make room.</summary>
    DropOldest,
}

/// <summary>
/// How a channel's message queue joins lines into messages. A message is sent when the first of these happens:
/// MaxLines lines are waiting, the oldest line has waited FlushAfter, or the next line would pass Discord's 2,000 characters.
/// Example: bot.ConfigureMessageQueue(logChannelId, new MessageQueueSettings { MaxLines = 50, FlushAfter = TimeSpan.FromSeconds(5) });
/// </summary>
public sealed record MessageQueueSettings
{
    /// <summary>Send as soon as this many lines are waiting, without waiting for the timer.</summary>
    public int MaxLines { get; init; } = 20;

    /// <summary>The longest the first line of a message waits before it is sent.</summary>
    public TimeSpan FlushAfter { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Put between lines in one message.</summary>
    public string Separator { get; init; } = "\n";

    /// <summary>
    /// Whether @mentions in the text ping anyone. Off by default, so queued text (often from users or logs) can't ping @everyone.
    /// </summary>
    public bool AllowMentions { get; init; }

    /// <summary>Most lines that may wait; see WhenFull.</summary>
    public int MaxWaitingLines { get; init; } = 1000;

    /// <summary>What to do with a new line when MaxWaitingLines are waiting.</summary>
    public QueueFullAction WhenFull { get; init; } = QueueFullAction.Refuse;

    /// <summary>A queue with nothing to send for this long is removed; the next line creates it again.</summary>
    public TimeSpan IdleRemoveAfter { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>While the channel's server is held back as heavy (see bot.Traffic), FlushAfter is multiplied by this, so more lines share a message.</summary>
    public double HeldBackSlowdown { get; init; } = 4;

    internal void Validate()
    {
        if (MaxLines < 1) throw new ArgumentOutOfRangeException(nameof(MaxLines), "Must be at least 1.");
        if (FlushAfter < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(FlushAfter));
        ArgumentNullException.ThrowIfNull(Separator);
        if (Separator.Length >= MessageLimit) throw new ArgumentOutOfRangeException(nameof(Separator));
        if (MaxWaitingLines < 1) throw new ArgumentOutOfRangeException(nameof(MaxWaitingLines), "Must be at least 1.");
        if (IdleRemoveAfter <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(IdleRemoveAfter));
        if (HeldBackSlowdown < 1) throw new ArgumentOutOfRangeException(nameof(HeldBackSlowdown), "Must be at least 1.");
    }

    /// <summary>Discord's most characters in one message's text.</summary>
    internal const int MessageLimit = DiscordLimits.MessageLength;
}

/// <summary>A channel's message queue stopped because Discord refused its messages. Raised on bot.MessageQueueStopped.</summary>
public sealed record MessageQueueStoppedEvent
{
    /// <summary>The channel.</summary>
    public ulong ChannelId { get; init; }

    /// <summary>Discord's reply: 403 when the bot may not post there, 404 when the channel is gone.</summary>
    public int StatusCode { get; init; }

    /// <summary>Lines that were waiting and are not sent.</summary>
    public int LinesDropped { get; init; }

    /// <summary>A sentence to log.</summary>
    public required string Message { get; init; }
}

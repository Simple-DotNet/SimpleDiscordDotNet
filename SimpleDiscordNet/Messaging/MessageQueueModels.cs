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
/// MaxLines lines are waiting, FlushAfter has passed since the queue took up the first line of the message, or the next
/// line would pass Discord's 2,000 characters. The queue takes up a line when it is free: a line that arrives while the
/// queue is still sending the message before waits for that send to finish, and then up to FlushAfter more (so more
/// lines share a message while sends are slow).
/// Example: bot.ConfigureMessageQueue(logChannelId, new MessageQueueSettings { MaxLines = 50, FlushAfter = TimeSpan.FromSeconds(5) });
/// </summary>
public sealed record MessageQueueSettings
{
    /// <summary>Send as soon as this many lines are waiting, without waiting for the timer.</summary>
    public int MaxLines { get; init; } = 20;

    /// <summary>
    /// The longest the queue waits for more lines after it takes up the first line of a message, before it sends. A line
    /// that arrives while the queue is still sending the message before is taken up when that send has finished, so it
    /// can wait for that send and then this long. At most about 49.7 days, including HeldBackSlowdown.
    /// </summary>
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

    /// <summary>A queue with nothing to send for this long is removed; the next line creates it again. At most about 49.7 days.</summary>
    public TimeSpan IdleRemoveAfter { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>While the channel's server is held back as heavy (see bot.Traffic), FlushAfter is multiplied by this, so more lines share a message.</summary>
    public double HeldBackSlowdown { get; init; } = 4;

    internal void Validate()
    {
        if (MaxLines < 1) throw new ArgumentOutOfRangeException(nameof(MaxLines), "Must be at least 1.");
        if (FlushAfter < TimeSpan.Zero || FlushAfter > MaxTimer)
            throw new ArgumentOutOfRangeException(nameof(FlushAfter), $"Must be from 0 to {MaxTimer.TotalDays:0.#} days.");
        ArgumentNullException.ThrowIfNull(Separator);
        if (Separator.Length >= MessageLimit) throw new ArgumentOutOfRangeException(nameof(Separator));
        if (MaxWaitingLines < 1) throw new ArgumentOutOfRangeException(nameof(MaxWaitingLines), "Must be at least 1.");
        if (IdleRemoveAfter <= TimeSpan.Zero || IdleRemoveAfter > MaxTimer)
            throw new ArgumentOutOfRangeException(nameof(IdleRemoveAfter), $"Must be more than 0 and at most {MaxTimer.TotalDays:0.#} days.");
        // Written so NaN fails too; infinity fails the product check below
        if (!(HeldBackSlowdown >= 1) || !double.IsFinite(HeldBackSlowdown))
            throw new ArgumentOutOfRangeException(nameof(HeldBackSlowdown), "Must be a number of at least 1.");
        if (FlushAfter.TotalMilliseconds * HeldBackSlowdown > MaxTimer.TotalMilliseconds)
            throw new ArgumentOutOfRangeException(nameof(HeldBackSlowdown), $"FlushAfter times HeldBackSlowdown must be at most {MaxTimer.TotalDays:0.#} days.");
    }

    /// <summary>Discord's most characters in one message's text.</summary>
    internal const int MessageLimit = DiscordLimits.MessageLength;

    /// <summary>
    /// The longest a queue's timers can run: CancellationTokenSource.CancelAfter takes at most 4,294,967,294 ms (about 49.7 days).
    /// </summary>
    internal static readonly TimeSpan MaxTimer = TimeSpan.FromMilliseconds((long)uint.MaxValue - 1);
}

/// <summary>
/// A channel's message queue stopped: Discord refused its messages, or an unexpected error stopped it. Raised on
/// bot.MessageQueueStopped. The next line queued for the channel starts a new queue.
/// </summary>
public sealed record MessageQueueStoppedEvent
{
    /// <summary>The channel.</summary>
    public ulong ChannelId { get; init; }

    /// <summary>Discord's reply: 403 when the bot may not post there, 404 when the channel is gone. 0 after an unexpected error.</summary>
    public int StatusCode { get; init; }

    /// <summary>
    /// Lines that will not be sent: those in the message Discord refused, the ones after it, and every line waiting.
    /// A long line split over several messages counts once, even if its first part was sent.
    /// </summary>
    public int LinesDropped { get; init; }

    /// <summary>A sentence to log.</summary>
    public required string Message { get; init; }
}

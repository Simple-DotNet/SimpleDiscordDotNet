using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Threading.Channels;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Rest;

namespace SimpleDiscordNet.Messaging;

/// <summary>
/// One queue per channel, created on first use. Each holds a channel of lines (many writers, one reader)
/// and one task that joins lines into messages and sends them through the normal REST path.
/// </summary>
internal sealed class MessageQueues
{
    private readonly ConcurrentDictionary<ulong, ChannelQueue> _queues = new();
    // Every queue whose task is running, also one already taken out of _queues (removed as idle while a last line
    // came in) that still sends what it holds: StopAsync waits for these, so none sends after it returns
    private readonly ConcurrentDictionary<ChannelQueue, byte> _running = new();
    private readonly ConcurrentDictionary<ulong, MessageQueueSettings> _settings = new();
    private readonly Func<ulong, string, bool, CancellationToken, Task> _send;
    private readonly Func<ulong, ulong?> _guildOf;
    private readonly Func<ulong, bool> _heldBack;
    private readonly NativeLogger _logger;
    private readonly CancellationTokenSource _abort = new();
    private MessageQueueSettings _defaults;
    private int _stopped; // 1 once StopAsync has started
    private int _enqueuing; // Enqueue calls past the stopped check; StopAsync waits for them before it looks at the queues

    /// <param name="send">Sends one message: channel, text, whether mentions may ping.</param>
    /// <param name="guildOf">The channel's server, when known.</param>
    /// <param name="heldBack">Whether a server is held back as heavy.</param>
    public MessageQueues(Func<ulong, string, bool, CancellationToken, Task> send, Func<ulong, ulong?> guildOf, Func<ulong, bool> heldBack, NativeLogger logger, MessageQueueSettings? defaults)
    {
        _send = send;
        _guildOf = guildOf;
        _heldBack = heldBack;
        _logger = logger;
        defaults ??= new MessageQueueSettings();
        defaults.Validate();
        _defaults = defaults;
    }

    public event Action<MessageQueueStoppedEvent>? Stopped;

    /// <summary>
    /// Whether a channel's messages join at a cap (channel ID, its server ID or 0): true when the channel's or its
    /// server's traffic rule caps calls with AtCapAction.Merge. Set by the bot; null merges nowhere. For such a
    /// channel, the lines that came in while a message was being sent (which waits while the cap is reached) are
    /// joined as soon as that send ends: as many as fit in Discord's 2,000 characters go in each message, whatever
    /// MaxLines says, with no FlushAfter wait, until none are left waiting.
    /// </summary>
    internal Func<ulong, ulong, bool>? MergesAtCap { get; set; }

    public MessageQueueSettings Defaults
    {
        get => Volatile.Read(ref _defaults);
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            value.Validate();
            Volatile.Write(ref _defaults, value);
        }
    }

    public void Configure(ulong channelId, MessageQueueSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        _settings[channelId] = settings;
    }

    public MessageQueueSettings SettingsFor(ulong channelId)
        => _settings.TryGetValue(channelId, out MessageQueueSettings? own) ? own : Defaults;

    public int Waiting(ulong channelId) => _queues.TryGetValue(channelId, out ChannelQueue? queue) ? queue.Waiting : 0;

    public bool Enqueue(ulong channelId, string text, ulong? guildId)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0) return false;

        // Both sides use full fences (this increment, StopAsync's exchange): either StopAsync sees this call and waits
        // for it to finish, so the queue it adds to is in StopAsync's list, or this call sees the stop and refuses
        Interlocked.Increment(ref _enqueuing);
        try
        {
            if (Volatile.Read(ref _stopped) == 1) return false;
            while (true)
            {
                ChannelQueue queue = _queues.GetOrAdd(channelId, static (id, owner) => new ChannelQueue(owner, id, owner.SettingsFor(id)), this);
                // Started here, not in GetOrAdd, which may build a queue that loses the race and is never used
                queue.EnsureStarted();
                if (guildId is { } g) queue.GuildId = g;
                if (queue.TryAdd(text, out bool retired)) return true;
                if (!retired) return false; // full, and its setting says refuse
                // It was retiring as this line came; the next pass creates a new queue
                _queues.TryRemove(new KeyValuePair<ulong, ChannelQueue>(channelId, queue));
            }
        }
        finally
        {
            Interlocked.Decrement(ref _enqueuing);
        }
    }

    /// <summary>Sends everything waiting, then stops every queue. New lines are refused from here on.</summary>
    public async Task StopAsync(TimeSpan timeout)
    {
        Interlocked.Exchange(ref _stopped, 1);
        // An Enqueue that got past the check before the stop is finishing (it never blocks), so its queue is in the list below
        SpinWait.SpinUntil(() => Volatile.Read(ref _enqueuing) == 0);
        // Every queue Enqueue made has been started by now (it starts it before it leaves), so the running list holds
        // them all, and also the ones already out of _queues that are still sending
        ChannelQueue[] queues = _queues.Values.Concat(_running.Keys).Distinct().ToArray();
        foreach (ChannelQueue queue in queues)
            queue.Retire();
        Task all = Task.WhenAll(queues.Select(q => q.Completion));
        using CancellationTokenSource limit = new(); // stops the timer as soon as the queues finish
        Task timer = Task.Delay(timeout, limit.Token);
        bool finished = await Task.WhenAny(all, timer).ConfigureAwait(false) == all;
        await limit.CancelAsync().ConfigureAwait(false);
        if (!finished)
        {
            _logger.Log(LogLevel.Warning, "Not every queued message was sent before the bot stopped.");
            await _abort.CancelAsync().ConfigureAwait(false);
        }
        _queues.Clear();
    }

    private void Remove(ChannelQueue queue) => _queues.TryRemove(new KeyValuePair<ulong, ChannelQueue>(queue.ChannelId, queue));

    private void RaiseStopped(MessageQueueStoppedEvent e)
    {
        _logger.Log(LogLevel.Warning, e.Message);
        if (Stopped is not { } handlers) return;
        foreach (Action<MessageQueueStoppedEvent> handler in handlers.GetInvocationList().Cast<Action<MessageQueueStoppedEvent>>())
        {
            try { handler(e); }
            catch (Exception ex) { _logger.Log(LogLevel.Error, $"A MessageQueueStopped handler failed: {ex.Message}", ex); }
        }
    }

    private sealed class ChannelQueue(MessageQueues owner, ulong channelId, MessageQueueSettings settings)
    {
        private readonly Channel<string> _lines = Channel.CreateBounded<string>(new BoundedChannelOptions(settings.MaxWaitingLines)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = settings.WhenFull == QueueFullAction.DropOldest ? BoundedChannelFullMode.DropOldest : BoundedChannelFullMode.Wait,
        });
        private volatile bool _retired;
        private int _started;
        private volatile Task _run = Task.CompletedTask;

        public ulong ChannelId => channelId;
        public ulong GuildId { get; set; }
        public Task Completion => _run;
        public int Waiting => _lines.Reader.CanCount ? _lines.Reader.Count : 0;

        public void EnsureStarted()
        {
            if (Interlocked.Exchange(ref _started, 1) == 0)
            {
                // Listed before the task starts, so it can't leave the list before it is in it
                owner._running[this] = 0;
                _run = Task.Run(RunAsync);
            }
        }

        public bool TryAdd(string text, out bool retired)
        {
            retired = _retired;
            if (retired) return false;
            if (_lines.Writer.TryWrite(text)) return true;
            retired = _retired;
            return false;
        }

        /// <summary>No more lines: what is waiting is sent, then the task ends.</summary>
        public void Retire()
        {
            _retired = true;
            _lines.Writer.TryComplete();
        }

        private async Task RunAsync()
        {
            ChannelReader<string> reader = _lines.Reader;
            StringBuilder text = new();
            List<Piece> batch = [];
            string? carry = null;
            int held = 0; // lines taken from the channel and not yet sent or reported dropped
            bool merge = false; // lines piled up during the last send and the channel merges at its cap: send them at once
            try
            {
                while (true)
                {
                    if (carry is null)
                    {
                        // Wait for a line. Nothing for the idle time removes the queue; the next line makes a new one.
                        using CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(owner._abort.Token);
                        idle.CancelAfter(settings.IdleRemoveAfter);
                        try
                        {
                            if (!await reader.WaitToReadAsync(idle.Token).ConfigureAwait(false)) return;
                        }
                        catch (OperationCanceledException) when (!owner._abort.IsCancellationRequested)
                        {
                            owner.Remove(this);
                            Retire();
                            continue;
                        }
                        if (!reader.TryRead(out carry)) continue;
                        held = 1;
                    }

                    batch.Clear();
                    int length = AddLine(batch, carry, 0);
                    carry = null;

                    TimeSpan flushAfter = settings.FlushAfter;
                    if (GuildId == 0 && owner._guildOf(channelId) is { } known) GuildId = known;
                    if (GuildId != 0 && owner._heldBack(GuildId)) flushAfter *= settings.HeldBackSlowdown;
                    // Merging: the lines already waiting go out together now, as many as fit in one message, without
                    // the MaxLines limit or the wait for more
                    int maxLines = merge ? int.MaxValue : settings.MaxLines;
                    if (merge) flushAfter = TimeSpan.Zero;

                    using (CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(owner._abort.Token))
                    {
                        deadline.CancelAfter(flushAfter);
                        while (batch.Count < maxLines && length < MessageQueueSettings.MessageLimit)
                        {
                            if (reader.TryRead(out string? line))
                            {
                                held++;
                                int added = length == 0 ? line.Length : length + settings.Separator.Length + line.Length;
                                if (added > MessageQueueSettings.MessageLimit && batch.Count > 0)
                                {
                                    carry = line; // starts the next message
                                    break;
                                }
                                length = AddLine(batch, line, length);
                                continue;
                            }
                            try
                            {
                                if (!await reader.WaitToReadAsync(deadline.Token).ConfigureAwait(false)) break; // retiring: send now
                            }
                            catch (OperationCanceledException) when (!owner._abort.IsCancellationRequested)
                            {
                                break; // the timer ran out
                            }
                        }
                    }

                    (int refused, int notSent) = await SendAsync(batch, text).ConfigureAwait(false);
                    int carried = carry is null ? 0 : 1;
                    if (refused != 0)
                    {
                        StopDropping(refused, notSent + carried, null);
                        return;
                    }
                    held = carried;
                    merge = (carry is not null || (reader.CanCount && reader.Count > 0))
                        && owner.MergesAtCap is { } merges && merges(channelId, GuildId);
                }
            }
            catch (OperationCanceledException) when (owner._abort.IsCancellationRequested)
            {
                // The bot stopped before everything could be sent
            }
            catch (Exception ex)
            {
                owner._logger.Log(LogLevel.Error, $"The message queue for channel {channelId} stopped: {ex.Message}", ex);
                StopDropping(0, held, ex);
            }
            finally
            {
                owner._running.TryRemove(this, out _);
            }
        }

        /// <summary>
        /// Removes the queue for good and says so on MessageQueueStopped: status is Discord's refusal (403, 404), or 0
        /// for an unexpected error. Lines still in the channel are dropped and counted with the ones already taken.
        /// </summary>
        private void StopDropping(int status, int linesTaken, Exception? error)
        {
            owner.Remove(this);
            Retire();
            int dropped = linesTaken;
            while (_lines.Reader.TryRead(out _)) dropped++;
            owner.RaiseStopped(new MessageQueueStoppedEvent
            {
                ChannelId = channelId,
                StatusCode = status,
                LinesDropped = dropped,
                Message = status switch
                {
                    403 => $"The message queue for channel {channelId} stopped: the bot may not post there. {dropped} line(s) dropped.",
                    404 => $"The message queue for channel {channelId} stopped: the channel is gone. {dropped} line(s) dropped.",
                    _ => $"The message queue for channel {channelId} stopped after an error: {error?.Message}. {dropped} line(s) dropped.",
                },
            });
        }

        /// <summary>Part of a message: a whole line, or one piece of a line longer than Discord's limit.</summary>
        private readonly record struct Piece(string Text, bool StartsLine);

        // Adds a line, splitting one longer than Discord's limit into pieces that each fill a message
        private int AddLine(List<Piece> batch, string line, int length)
        {
            if (line.Length <= MessageQueueSettings.MessageLimit)
            {
                batch.Add(new Piece(line, true));
                return length == 0 ? line.Length : length + settings.Separator.Length + line.Length;
            }
            int start = 0;
            while (start < line.Length)
            {
                int end = Math.Min(start + MessageQueueSettings.MessageLimit, line.Length);
                // Never cut between the two halves of a surrogate pair (an emoji, for example)
                if (end < line.Length && char.IsHighSurrogate(line[end - 1]) && char.IsLowSurrogate(line[end]))
                    end--;
                batch.Add(new Piece(line[start..end], start == 0));
                start = end;
            }
            return MessageQueueSettings.MessageLimit; // full: send now
        }

        /// <summary>
        /// Joins the pieces into as few messages as fit and sends them. When Discord refuses the channel for good,
        /// returns its status and the lines not sent: those in the refused message and after it (a line whose first
        /// piece was sent still counts as not sent). Otherwise (0, 0).
        /// </summary>
        private async Task<(int Refused, int NotSent)> SendAsync(List<Piece> batch, StringBuilder text)
        {
            text.Clear();
            int first = 0; // the first piece of the message being built
            for (int i = 0; i < batch.Count; i++)
            {
                string piece = batch[i].Text;
                if (text.Length > 0 && text.Length + settings.Separator.Length + piece.Length > MessageQueueSettings.MessageLimit)
                {
                    int status = await SendOneAsync(text.ToString()).ConfigureAwait(false);
                    if (status != 0) return (status, LinesFrom(batch, first));
                    text.Clear();
                    first = i;
                }
                if (text.Length > 0) text.Append(settings.Separator);
                text.Append(piece);
            }
            if (text.Length == 0) return (0, 0);
            int last = await SendOneAsync(text.ToString()).ConfigureAwait(false);
            return last == 0 ? (0, 0) : (last, LinesFrom(batch, first));
        }

        private static int LinesFrom(List<Piece> batch, int first)
        {
            int lines = batch[first].StartsLine ? 0 : 1;
            for (int i = first; i < batch.Count; i++)
            {
                if (batch[i].StartsLine) lines++;
            }
            return lines;
        }

        /// <summary>
        /// Sends one message. Returns 0 when the queue goes on (sent, or this message failed and was logged), or
        /// Discord's status (403, 404) when it refused the channel for good. Throws only when the bot is stopping.
        /// </summary>
        private async Task<int> SendOneAsync(string message)
        {
            try
            {
                await owner._send(channelId, message, settings.AllowMentions, owner._abort.Token).ConfigureAwait(false);
                return 0;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                return (int)ex.StatusCode!.Value;
            }
            catch (RestCallDroppedException ex)
            {
                owner._logger.Log(LogLevel.Warning, $"A queued message for channel {channelId} was dropped: {ex.Message}");
                return 0;
            }
            catch (OperationCanceledException) when (owner._abort.IsCancellationRequested)
            {
                throw; // the bot is stopping
            }
            catch (Exception ex)
            {
                // Any other failure, including a timeout: HttpClient reports one as a TaskCanceledException that isn't
                // our cancellation. This message is lost; the queue and the lines waiting go on.
                owner._logger.Log(LogLevel.Error, $"A queued message for channel {channelId} couldn't be sent: {ex.Message}", ex);
                return 0;
            }
        }
    }
}

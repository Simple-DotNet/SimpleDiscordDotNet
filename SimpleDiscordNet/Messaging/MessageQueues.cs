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
    private readonly ConcurrentDictionary<ulong, MessageQueueSettings> _settings = new();
    private readonly Func<ulong, string, bool, CancellationToken, Task> _send;
    private readonly Func<ulong, ulong?> _guildOf;
    private readonly Func<ulong, bool> _heldBack;
    private readonly NativeLogger _logger;
    private readonly CancellationTokenSource _abort = new();
    private MessageQueueSettings _defaults;
    private volatile bool _stopped;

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
        if (_stopped || text.Length == 0) return false;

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
            if (_stopped) return false;
        }
    }

    /// <summary>Sends everything waiting, then stops every queue. New lines are refused from here on.</summary>
    public async Task StopAsync(TimeSpan timeout)
    {
        _stopped = true;
        ChannelQueue[] queues = _queues.Values.ToArray();
        foreach (ChannelQueue queue in queues)
            queue.Retire();
        Task all = Task.WhenAll(queues.Select(q => q.Completion));
        if (await Task.WhenAny(all, Task.Delay(timeout)).ConfigureAwait(false) != all)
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
                _run = Task.Run(RunAsync);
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
            List<string> batch = [];
            string? carry = null;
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
                    }

                    batch.Clear();
                    int length = AddLine(batch, carry, 0);
                    carry = null;

                    TimeSpan flushAfter = settings.FlushAfter;
                    if (GuildId == 0 && owner._guildOf(channelId) is { } known) GuildId = known;
                    if (GuildId != 0 && owner._heldBack(GuildId)) flushAfter *= settings.HeldBackSlowdown;

                    using (CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(owner._abort.Token))
                    {
                        deadline.CancelAfter(flushAfter);
                        while (batch.Count < settings.MaxLines && length < MessageQueueSettings.MessageLimit)
                        {
                            if (reader.TryRead(out string? line))
                            {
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

                    if (!await SendAsync(batch, text).ConfigureAwait(false)) return;
                }
            }
            catch (OperationCanceledException) when (owner._abort.IsCancellationRequested)
            {
                // The bot stopped before everything could be sent
            }
            catch (Exception ex)
            {
                owner._logger.Log(LogLevel.Error, $"The message queue for channel {channelId} stopped: {ex.Message}", ex);
                owner.Remove(this);
                Retire();
            }
        }

        // Adds a line, splitting one longer than Discord's limit into pieces that each fill a message
        private int AddLine(List<string> batch, string line, int length)
        {
            if (line.Length <= MessageQueueSettings.MessageLimit)
            {
                batch.Add(line);
                return length == 0 ? line.Length : length + settings.Separator.Length + line.Length;
            }
            for (int start = 0; start < line.Length; start += MessageQueueSettings.MessageLimit)
                batch.Add(line.Substring(start, Math.Min(MessageQueueSettings.MessageLimit, line.Length - start)));
            return MessageQueueSettings.MessageLimit; // full: send now
        }

        // Joins the lines into as few messages as fit and sends them. False when Discord refused the channel for good.
        private async Task<bool> SendAsync(List<string> batch, StringBuilder text)
        {
            text.Clear();
            foreach (string line in batch)
            {
                if (text.Length > 0 && text.Length + settings.Separator.Length + line.Length > MessageQueueSettings.MessageLimit)
                {
                    if (!await SendOneAsync(text.ToString()).ConfigureAwait(false)) return false;
                    text.Clear();
                }
                if (text.Length > 0) text.Append(settings.Separator);
                text.Append(line);
            }
            return text.Length == 0 || await SendOneAsync(text.ToString()).ConfigureAwait(false);
        }

        private async Task<bool> SendOneAsync(string message)
        {
            try
            {
                await owner._send(channelId, message, settings.AllowMentions, owner._abort.Token).ConfigureAwait(false);
                return true;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                owner.Remove(this);
                Retire();
                int dropped = 0;
                while (_lines.Reader.TryRead(out _)) dropped++;
                int status = (int)ex.StatusCode!.Value;
                owner.RaiseStopped(new MessageQueueStoppedEvent
                {
                    ChannelId = channelId,
                    StatusCode = status,
                    LinesDropped = dropped,
                    Message = status == 403
                        ? $"The message queue for channel {channelId} stopped: the bot may not post there. {dropped} waiting line(s) dropped."
                        : $"The message queue for channel {channelId} stopped: the channel is gone. {dropped} waiting line(s) dropped.",
                });
                return false;
            }
            catch (RestCallDroppedException ex)
            {
                owner._logger.Log(LogLevel.Warning, $"A queued message for channel {channelId} was dropped: {ex.Message}");
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                owner._logger.Log(LogLevel.Error, $"A queued message for channel {channelId} couldn't be sent: {ex.Message}", ex);
                return true;
            }
        }
    }
}

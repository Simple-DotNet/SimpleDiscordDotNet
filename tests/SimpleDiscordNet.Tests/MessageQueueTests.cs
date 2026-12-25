using System.Net;
using System.Threading.Channels;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Messaging;
using Xunit;

namespace SimpleDiscordNet.Tests;

public class MessageQueueTests : IAsyncLifetime
{
    private readonly Channel<(ulong Channel, string Text, bool Mentions)> _sent = Channel.CreateUnbounded<(ulong, string, bool)>();
    private readonly List<MessageQueues> _made = [];
    private Func<ulong, string, Task>? _sendHook;

    private MessageQueues Make(MessageQueueSettings? defaults = null, Func<ulong, bool>? heldBack = null)
    {
        MessageQueues queues = new(async (channel, text, mentions, ct) =>
        {
            if (_sendHook is { } hook) await hook(channel, text);
            _sent.Writer.TryWrite((channel, text, mentions));
        }, _ => null, heldBack ?? (_ => false), new NativeLogger(), defaults);
        _made.Add(queues);
        return queues;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>Stops every queue a test made, so none keeps a task running after the test (one the test already stopped has nothing left to wait for).</summary>
    public async Task DisposeAsync()
    {
        _sendHook = null;
        foreach (MessageQueues queues in _made)
            await queues.StopAsync(TimeSpan.FromSeconds(5));
    }

    private async Task<(ulong Channel, string Text, bool Mentions)> NextAsync(double seconds = 5)
        => await _sent.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(seconds));

    [Fact]
    public async Task Reaching_the_line_limit_sends_at_once_without_mentions()
    {
        MessageQueues queues = Make(new MessageQueueSettings { MaxLines = 3, FlushAfter = TimeSpan.FromMinutes(1) });

        Assert.True(queues.Enqueue(9, "a", null));
        Assert.True(queues.Enqueue(9, "b", null));
        Assert.True(queues.Enqueue(9, "c", null));

        (ulong channel, string text, bool mentions) = await NextAsync();
        Assert.Equal(9UL, channel);
        Assert.Equal("a\nb\nc", text);
        Assert.False(mentions);
    }

    [Fact]
    public async Task The_timer_sends_what_is_waiting()
    {
        MessageQueues queues = Make(new MessageQueueSettings { MaxLines = 100, FlushAfter = TimeSpan.FromMilliseconds(200), Separator = " | " });

        queues.Enqueue(9, "one", null);
        queues.Enqueue(9, "two", null);

        Assert.Equal("one | two", (await NextAsync()).Text);
    }

    [Fact]
    public async Task Text_past_2000_characters_starts_a_new_message_and_a_long_line_is_split()
    {
        MessageQueues queues = Make(new MessageQueueSettings { MaxLines = 100, FlushAfter = TimeSpan.FromMilliseconds(200) });

        queues.Enqueue(9, new string('a', 1500), null);
        queues.Enqueue(9, new string('b', 600), null);
        Assert.Equal(1500, (await NextAsync()).Text.Length);
        Assert.Equal(600, (await NextAsync()).Text.Length);

        queues.Enqueue(9, new string('c', 4500), null);
        int[] lengths = [(await NextAsync()).Text.Length, (await NextAsync()).Text.Length, (await NextAsync()).Text.Length];
        Assert.Equal(new[] { 2000, 2000, 500 }, lengths);
    }

    [Fact]
    public async Task A_full_queue_refuses_or_drops_the_oldest_as_set()
    {
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _sendHook = (_, _) => release.Task;
        MessageQueues queues = Make(new MessageQueueSettings { MaxLines = 1, FlushAfter = TimeSpan.Zero, MaxWaitingLines = 2 });

        queues.Enqueue(9, "sending", null);
        await WaitUntil(() => queues.Waiting(9) == 0); // taken by the sender, which is now blocked
        Assert.True(queues.Enqueue(9, "w1", null));
        Assert.True(queues.Enqueue(9, "w2", null));
        Assert.False(queues.Enqueue(9, "refused", null));

        queues.Configure(10, new MessageQueueSettings { MaxLines = 1, FlushAfter = TimeSpan.Zero, MaxWaitingLines = 2, WhenFull = QueueFullAction.DropOldest });
        queues.Enqueue(10, "sending", null);
        await WaitUntil(() => queues.Waiting(10) == 0);
        queues.Enqueue(10, "old", null);
        queues.Enqueue(10, "mid", null);
        Assert.True(queues.Enqueue(10, "new", null));
        Assert.Equal(2, queues.Waiting(10));

        release.SetResult();
        List<string> texts = [];
        for (int i = 0; i < 6; i++) texts.Add((await NextAsync()).Text);
        Assert.DoesNotContain("refused", texts);
        Assert.DoesNotContain("old", texts);
        Assert.Contains("new", texts);
    }

    [Fact]
    public async Task A_channel_Discord_refuses_stops_its_queue_and_says_so()
    {
        _sendHook = (_, _) => throw new HttpRequestException("no", null, HttpStatusCode.Forbidden);
        MessageQueues queues = Make(new MessageQueueSettings { MaxLines = 1, FlushAfter = TimeSpan.Zero });
        TaskCompletionSource<MessageQueueStoppedEvent> stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        queues.Stopped += e => stopped.TrySetResult(e);

        queues.Enqueue(9, "x", null);

        MessageQueueStoppedEvent e = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(9UL, e.ChannelId);
        Assert.Equal(403, e.StatusCode);

        // A later line makes a new queue
        _sendHook = null;
        await WaitUntil(() => queues.Enqueue(9, "again", null));
        Assert.Equal("again", (await NextAsync()).Text);
    }

    [Fact]
    public async Task Stopping_sends_everything_waiting_and_refuses_new_lines()
    {
        MessageQueues queues = Make(new MessageQueueSettings { MaxLines = 100, FlushAfter = TimeSpan.FromMinutes(1) });
        queues.Enqueue(9, "a", null);
        queues.Enqueue(9, "b", null);

        await queues.StopAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("a\nb", (await NextAsync()).Text);
        Assert.False(queues.Enqueue(9, "late", null));
    }

    [Fact]
    public void Bad_settings_are_refused()
    {
        MessageQueues queues = Make();
        Assert.Throws<ArgumentOutOfRangeException>(() => queues.Configure(1, new MessageQueueSettings { MaxLines = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => queues.Defaults = new MessageQueueSettings { HeldBackSlowdown = 0.5 });
    }

    [Fact]
    public async Task A_send_timeout_loses_that_message_only_and_the_queue_goes_on()
    {
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        _sendHook = async (_, _) =>
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            await release.Task;
            // What HttpClient throws when its timeout passes: a cancellation that isn't the queue's
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException());
        };
        MessageQueues queues = Make(new MessageQueueSettings { MaxLines = 1, FlushAfter = TimeSpan.Zero });
        int stops = 0;
        queues.Stopped += _ => Interlocked.Increment(ref stops);

        queues.Enqueue(9, "times out", null);
        await WaitUntil(() => queues.Waiting(9) == 0); // taken by the sender, which is now blocked
        Assert.True(queues.Enqueue(9, "b", null));
        Assert.True(queues.Enqueue(9, "c", null));
        release.SetResult();

        Assert.Equal("b", (await NextAsync()).Text);
        Assert.Equal("c", (await NextAsync()).Text);
        Assert.Equal(0, Volatile.Read(ref stops));
    }

    [Fact]
    public async Task An_unexpected_error_stops_the_queue_and_says_so()
    {
        MessageQueues queues = Make(new MessageQueueSettings { MaxLines = 1, FlushAfter = TimeSpan.Zero }, heldBack: _ => throw new InvalidOperationException("broken"));
        TaskCompletionSource<MessageQueueStoppedEvent> stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        queues.Stopped += e => stopped.TrySetResult(e);

        queues.Enqueue(9, "x", 5);

        MessageQueueStoppedEvent e = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, e.StatusCode);
        Assert.Equal(1, e.LinesDropped);
        Assert.Contains("broken", e.Message);
    }

    [Fact]
    public async Task Lines_dropped_counts_the_refused_message_the_carried_line_and_the_waiting_ones()
    {
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _sendHook = async (_, _) =>
        {
            await release.Task;
            throw new HttpRequestException("no", null, HttpStatusCode.Forbidden);
        };
        MessageQueues queues = Make(new MessageQueueSettings { MaxLines = 100, FlushAfter = TimeSpan.FromMinutes(1) });
        TaskCompletionSource<MessageQueueStoppedEvent> stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        queues.Stopped += e => stopped.TrySetResult(e);

        // The second line doesn't fit beside the first, so the first is sent alone and the second carried to the next message
        queues.Enqueue(9, new string('a', 1500), null);
        queues.Enqueue(9, new string('b', 1500), null);
        queues.Enqueue(9, "waiting", null);
        await WaitUntil(() => queues.Waiting(9) == 1);
        release.SetResult();

        MessageQueueStoppedEvent e = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, e.LinesDropped);
    }

    [Fact]
    public async Task A_long_line_counts_once_when_dropped()
    {
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _sendHook = async (_, _) =>
        {
            await release.Task;
            throw new HttpRequestException("gone", null, HttpStatusCode.NotFound);
        };
        MessageQueues queues = Make(new MessageQueueSettings { MaxLines = 100, FlushAfter = TimeSpan.FromMinutes(1) });
        TaskCompletionSource<MessageQueueStoppedEvent> stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        queues.Stopped += e => stopped.TrySetResult(e);

        queues.Enqueue(9, new string('c', 4500), null); // three messages' worth, sent at once
        await WaitUntil(() => queues.Waiting(9) == 0);
        queues.Enqueue(9, "waiting", null);
        release.SetResult();

        MessageQueueStoppedEvent e = await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(404, e.StatusCode);
        Assert.Equal(2, e.LinesDropped);
    }

    [Fact]
    public async Task A_long_line_is_never_cut_inside_a_surrogate_pair()
    {
        MessageQueues queues = Make(new MessageQueueSettings { MaxLines = 100, FlushAfter = TimeSpan.FromMilliseconds(200) });

        // The emoji's two halves sit at positions 1999 and 2000, across Discord's 2,000-character limit
        queues.Enqueue(9, new string('a', 1999) + "\U0001F600" + "b", null);

        string first = (await NextAsync()).Text;
        string second = (await NextAsync()).Text;
        Assert.Equal(new string('a', 1999), first);
        Assert.Equal("\U0001F600b", second);
    }

    [Fact]
    public void Timers_past_what_CancelAfter_takes_are_refused()
    {
        MessageQueues queues = Make();
        Assert.Throws<ArgumentOutOfRangeException>(() => queues.Configure(1, new MessageQueueSettings { FlushAfter = TimeSpan.FromDays(50) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => queues.Configure(1, new MessageQueueSettings { IdleRemoveAfter = TimeSpan.FromDays(50) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => queues.Configure(1, new MessageQueueSettings { FlushAfter = TimeSpan.FromDays(20), HeldBackSlowdown = 4 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => queues.Configure(1, new MessageQueueSettings { HeldBackSlowdown = double.NaN }));
        Assert.Throws<ArgumentOutOfRangeException>(() => queues.Configure(1, new MessageQueueSettings { HeldBackSlowdown = double.PositiveInfinity }));
    }

    [Fact]
    public async Task The_longest_allowed_timers_work()
    {
        MessageQueues queues = Make(new MessageQueueSettings { MaxLines = 1, FlushAfter = MessageQueueSettings.MaxTimer, IdleRemoveAfter = MessageQueueSettings.MaxTimer, HeldBackSlowdown = 1 });

        queues.Enqueue(9, "x", 5);

        Assert.Equal("x", (await NextAsync()).Text);
    }

    [Fact]
    public async Task A_held_back_servers_queue_waits_FlushAfter_times_the_slowdown()
    {
        MessageQueues queues = Make(new MessageQueueSettings { MaxLines = 100, FlushAfter = TimeSpan.FromMilliseconds(300), HeldBackSlowdown = 10 }, heldBack: guild => guild == 77);
        long start = System.Diagnostics.Stopwatch.GetTimestamp();

        queues.Enqueue(5, "normal", 66);
        queues.Enqueue(9, "slow", 77);
        (ulong Channel, string Text, bool Mentions)[] sent = [await NextAsync(), await NextAsync(15)];
        TimeSpan slowAfter = System.Diagnostics.Stopwatch.GetElapsedTime(start);

        Assert.Equal(["normal", "slow"], sent.Select(s => s.Text)); // the normal one went first
        Assert.Equal([5UL, 9UL], sent.Select(s => s.Channel));
        // 300 ms times 10: never sooner (a lower bound only, so a slow machine can't fail it)
        Assert.True(slowAfter >= TimeSpan.FromMilliseconds(2900), $"Sent after {slowAfter}.");
    }

    [Fact]
    public async Task An_idle_queue_is_removed_and_the_next_line_makes_a_new_one()
    {
        MessageQueues queues = Make(new MessageQueueSettings { MaxLines = 1, IdleRemoveAfter = TimeSpan.FromMilliseconds(200) });
        System.Collections.IDictionary all = (System.Collections.IDictionary)typeof(MessageQueues)
            .GetField("_queues", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(queues)!;

        // Read right after Enqueue, which makes the queue and gives it a line, so it isn't idle yet
        Assert.True(queues.Enqueue(9, "first", null));
        object? before = all[9UL];
        Assert.Equal("first", (await NextAsync()).Text);
        Assert.NotNull(before);

        await WaitUntil(() => all.Count == 0); // nothing for the idle time: removed

        Assert.True(queues.Enqueue(9, "second", null));
        object? after = all[9UL];
        Assert.Equal("second", (await NextAsync()).Text);
        Assert.NotNull(after);
        Assert.NotSame(before, after);
    }

    [Fact]
    public async Task Every_line_accepted_while_stopping_is_sent_before_the_stop_returns()
    {
        for (int round = 0; round < 20; round++)
        {
            Channel<(ulong, string, bool)> sent = Channel.CreateUnbounded<(ulong, string, bool)>();
            MessageQueues queues = new((channel, text, mentions, _) =>
            {
                sent.Writer.TryWrite((channel, text, mentions));
                return Task.CompletedTask;
            }, _ => null, _ => false, new NativeLogger(), new MessageQueueSettings { MaxLines = 100, FlushAfter = TimeSpan.FromMinutes(1) });

            int accepted = 0;
            // On threads of their own, and each ends at its first refusal (only the stop refuses here, and for good): writers
            // that kept going would hold every core of a small machine, and other tests would run into their time limits
            Task[] writers = Enumerable.Range(0, 4).Select(w => Task.Factory.StartNew(() =>
            {
                // Every line goes to a new channel, so each one creates a queue: the window the stop could miss
                for (ulong i = 0; queues.Enqueue(((ulong)w << 32) | i, "x", null); i++)
                    Interlocked.Increment(ref accepted);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

            // The stop comes while the writers are busy, after a number of lines and not after a time, so a slow machine
            // doesn't pile up more of them
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref accepted) >= 200, TimeSpan.FromSeconds(10)));
            await queues.StopAsync(TimeSpan.FromSeconds(10));
            int sentBeforeStopReturned = sent.Reader.Count;
            await Task.WhenAll(writers);

            Assert.Equal(Volatile.Read(ref accepted), sentBeforeStopReturned);
        }
    }

    // The condition is evaluated once per round (one of them enqueues a line, which must happen once)
    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 200; i++)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        Assert.Fail("The condition wasn't met in time.");
    }
}

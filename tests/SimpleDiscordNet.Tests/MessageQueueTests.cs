using System.Net;
using System.Threading.Channels;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Messaging;
using Xunit;

namespace SimpleDiscordNet.Tests;

public class MessageQueueTests
{
    private readonly Channel<(ulong Channel, string Text, bool Mentions)> _sent = Channel.CreateUnbounded<(ulong, string, bool)>();
    private Func<ulong, string, Task>? _sendHook;

    private MessageQueues Make(MessageQueueSettings? defaults = null, Func<ulong, bool>? heldBack = null)
        => new(async (channel, text, mentions, ct) =>
        {
            if (_sendHook is { } hook) await hook(channel, text);
            _sent.Writer.TryWrite((channel, text, mentions));
        }, _ => null, heldBack ?? (_ => false), new NativeLogger(), defaults);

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

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }
}

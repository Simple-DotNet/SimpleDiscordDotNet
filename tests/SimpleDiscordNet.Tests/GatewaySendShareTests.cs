using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Rest;
using Xunit;

namespace SimpleDiscordNet.Tests;

/// <summary>
/// A clock that only moves when told to, timestamps included. Timers made from it fire, on the thread that moves it,
/// when it passes their time.
/// </summary>
internal sealed class GatewayTestClock : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<ClockTimer> _timers = [];
    private long _ticks = TimeSpan.TicksPerDay;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (_lock) return _ticks;
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock) return DateTimeOffset.UnixEpoch.AddTicks(_ticks);
    }

    public void Advance(TimeSpan by)
    {
        List<ClockTimer> due;
        lock (_lock)
        {
            _ticks += by.Ticks;
            due = _timers.Where(t => t.Due <= _ticks).OrderBy(t => t.Due).ToList();
            foreach (ClockTimer timer in due) _timers.Remove(timer);
        }
        foreach (ClockTimer timer in due) timer.Fire();
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ClockTimer timer = new(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class ClockTimer(GatewayTestClock clock, TimerCallback callback, object? state) : ITimer
    {
        public long Due { get; private set; }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._lock)
            {
                clock._timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan) return true;
                Due = clock._ticks + dueTime.Ticks;
                clock._timers.Add(this);
            }
            return true;
        }

        public void Dispose()
        {
            lock (clock._lock) clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// The fair share of one connection's gateway send budget: servers take turns, the bot's own sends go first,
/// held-back servers go last, queues are bounded, and heartbeats never wait.
/// </summary>
public sealed class GatewaySendShareTests
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);
    private static readonly GatewayTicket ServerA = new(1, GatewayPriority.Client);
    private static readonly GatewayTicket ServerB = new(2, GatewayPriority.Client);

    private static (GatewaySendBudget Budget, GatewayTestClock Clock, List<GatewayTicket> Granted) NewBudget(int limit, int maxWaitingPerServer)
    {
        GatewayTestClock clock = new();
        GatewaySendBudget budget = new(limit, Window, maxWaitingPerServer, clock);
        List<GatewayTicket> granted = [];
        budget.Granted = granted.Add;
        return (budget, clock, granted);
    }

    /// <summary>Takes the whole window with sends that go at once.</summary>
    private static void Fill(GatewaySendBudget budget, GatewayTicket ticket)
    {
        for (int i = 0; i < budget.Limit; i++)
            Assert.True(budget.WaitAsync(ticket, CancellationToken.None).IsCompletedSuccessfully);
    }

    /// <summary>
    /// Waits, for at most 5 seconds, until this many waiting sends were given room. The budget hands them out on the
    /// thread that moves the clock, so it is already true; a budget that wakes its sends on other threads needs the wait.
    /// </summary>
    private static async Task WaitForGrantsAsync(List<GatewayTicket> granted, int count)
    {
        for (int i = 0; i < 250 && granted.Count < count; i++) await Task.Delay(20);
    }

    private static List<Task> Queue(GatewaySendBudget budget, GatewayTicket ticket, int count, CancellationToken ct = default)
    {
        List<Task> tasks = [];
        for (int i = 0; i < count; i++) tasks.Add(budget.WaitAsync(ticket, ct).AsTask());
        return tasks;
    }

    [Fact]
    public async Task A_server_flooding_a_connection_does_not_take_the_share_of_another_server_on_it()
    {
        (GatewaySendBudget budget, GatewayTestClock clock, List<GatewayTicket> granted) = NewBudget(110, 1000);
        using (budget)
        {
            Fill(budget, ServerA);
            List<Task> flood = Queue(budget, ServerA, 300);
            List<Task> other = Queue(budget, ServerB, 5);

            clock.Advance(Window);
            await WaitForGrantsAsync(granted, 110);

            // The window's 110 sends: every one of B's 5, taking turns with A from the start
            Assert.Equal(110, granted.Count);
            Assert.Equal(5, granted.Count(t => t.GuildId == ServerB.GuildId));
            Assert.Equal(new ulong[] { 1, 2, 1, 2, 1, 2, 1, 2, 1, 2, 1 }, granted.Take(11).Select(t => t.GuildId));
            await Task.WhenAll(other).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(300 - 105, flood.Count(t => !t.IsCompleted));
        }
    }

    [Fact]
    public async Task Two_servers_flooding_one_connection_get_half_each()
    {
        (GatewaySendBudget budget, GatewayTestClock clock, List<GatewayTicket> granted) = NewBudget(110, 1000);
        using (budget)
        {
            Fill(budget, ServerA);
            Queue(budget, ServerA, 300);
            Queue(budget, ServerB, 300);

            clock.Advance(Window);
            await WaitForGrantsAsync(granted, 110);

            Assert.Equal(110, granted.Count);
            Assert.Equal(55, granted.Count(t => t.GuildId == ServerA.GuildId));
            Assert.Equal(55, granted.Count(t => t.GuildId == ServerB.GuildId));
        }
    }

    [Fact]
    public async Task The_bots_own_sends_go_before_sends_queued_for_hosted_clients()
    {
        (GatewaySendBudget budget, GatewayTestClock clock, List<GatewayTicket> granted) = NewBudget(2, 100);
        using (budget)
        {
            Fill(budget, ServerA);
            List<Task> clients = [.. Queue(budget, ServerA, 3), .. Queue(budget, ServerB, 3)];
            List<Task> own = [.. Queue(budget, GatewayTicket.Own(), 1), .. Queue(budget, GatewayTicket.Own(5), 1)];

            clock.Advance(Window);
            await WaitForGrantsAsync(granted, 2);

            Assert.Equal(new[] { GatewayTicket.Own(), GatewayTicket.Own(5) }, granted);
            await Task.WhenAll(own).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.All(clients, t => Assert.False(t.IsCompleted));

            clock.Advance(Window);
            await WaitForGrantsAsync(granted, 4);
            Assert.Equal(new[] { ServerA, ServerB }, granted.Skip(2));
        }
    }

    [Fact]
    public async Task A_held_back_server_gets_less_than_a_normal_one_and_its_turn_once_the_others_are_served()
    {
        GatewayTicket heldBack = new(3, GatewayPriority.HeldBack);
        (GatewaySendBudget budget, GatewayTestClock clock, List<GatewayTicket> granted) = NewBudget(10, 100);
        using (budget)
        {
            Fill(budget, ServerA);
            // The held-back server asks first, and both ask for the same
            Queue(budget, heldBack, 20);
            Queue(budget, ServerA, 20);

            clock.Advance(Window);
            await WaitForGrantsAsync(granted, 10);
            clock.Advance(Window);
            await WaitForGrantsAsync(granted, 20);

            Assert.Equal(20, granted.Count(t => t == ServerA));
            Assert.Equal(0, granted.Count(t => t == heldBack));

            clock.Advance(Window);
            await WaitForGrantsAsync(granted, 30);
            Assert.Equal(10, granted.Count(t => t == heldBack));
        }
    }

    [Fact]
    public void A_held_back_servers_client_sends_get_the_held_back_ticket_and_the_others_the_client_one()
    {
        using RateLimiter limiter = new();
        TrafficControl traffic = new(limiter, _ => 0, null);
        traffic.SetServerRule(7, new TrafficRule { AlwaysHeldBack = true });

        Assert.Equal(new GatewayTicket(7, GatewayPriority.HeldBack), traffic.ClientGatewayTicket(7));
        Assert.Equal(new GatewayTicket(8, GatewayPriority.Client), traffic.ClientGatewayTicket(8));
    }

    [Fact]
    public async Task A_full_server_queue_refuses_the_next_send_and_other_servers_still_queue()
    {
        (GatewaySendBudget budget, _, _) = NewBudget(1, 3);
        using (budget)
        {
            Fill(budget, ServerA);
            Queue(budget, ServerA, 3);

            ValueTask refused = budget.WaitAsync(ServerA, CancellationToken.None);
            Assert.True(refused.IsFaulted);
            GatewaySendDroppedException ex = await Assert.ThrowsAsync<GatewaySendDroppedException>(() => refused.AsTask());
            Assert.Contains("server 1 already has 3 sends waiting", ex.Message);

            Assert.False(budget.WaitAsync(ServerB, CancellationToken.None).IsCompleted);
            Assert.Equal(4, budget.Waiting);
        }
    }

    [Fact]
    public async Task A_cancelled_waiting_send_leaves_the_queue_and_never_gets_room()
    {
        (GatewaySendBudget budget, GatewayTestClock clock, List<GatewayTicket> granted) = NewBudget(1, 2);
        using (budget)
        {
            Fill(budget, ServerA);
            using CancellationTokenSource cancel = new();
            Task first = budget.WaitAsync(ServerA, cancel.Token).AsTask();
            Task second = budget.WaitAsync(ServerA, CancellationToken.None).AsTask();
            Assert.True(budget.WaitAsync(ServerA, CancellationToken.None).IsFaulted); // full

            cancel.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            Assert.Equal(1, budget.Waiting);
            Task third = budget.WaitAsync(ServerA, CancellationToken.None).AsTask(); // its place is free again
            Assert.Equal(2, budget.Waiting);

            clock.Advance(Window);
            await second.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Single(granted);
            Assert.False(third.IsCompleted);
        }
    }

    [Fact]
    public void A_send_whose_token_is_already_cancelled_is_not_queued()
    {
        (GatewaySendBudget budget, _, _) = NewBudget(1, 2);
        using (budget)
        {
            Fill(budget, ServerA);
            ValueTask send = budget.WaitAsync(ServerA, new CancellationToken(true));
            Assert.True(send.IsCanceled);
            Assert.Equal(0, budget.Waiting);
        }
    }

    [Fact]
    public void A_free_slot_is_taken_synchronously_without_allocating()
    {
        using GatewaySendBudget budget = new(110, Window, 110);
        for (int i = 0; i < 110; i++) Assert.True(budget.WaitAsync(ServerA, CancellationToken.None).IsCompletedSuccessfully);

        // The least over a few rounds: a one-off allocation by the runtime on this thread (compiling the method a second
        // time, say) isn't the budget's, while one the budget makes on each call shows in every round
        long least = long.MaxValue;
        for (int round = 0; round < 5 && least != 0; round++)
        {
            budget.Reset(); // the window's queue keeps its size

            long before = GC.GetAllocatedBytesForCurrentThread();
            int completed = 0;
            for (int i = 0; i < 110; i++)
            {
                if (budget.WaitAsync(ServerA, CancellationToken.None).IsCompletedSuccessfully) completed++;
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal(110, completed);
            Assert.Equal(110, budget.Used);
            least = Math.Min(least, allocated);
        }

        Assert.Equal(0, least);
    }

    [Fact]
    public async Task A_new_connection_lets_waiting_sends_go_and_dispose_fails_the_rest()
    {
        (GatewaySendBudget budget, _, List<GatewayTicket> granted) = NewBudget(2, 10);
        Fill(budget, ServerA);
        List<Task> waiting = Queue(budget, ServerA, 3);

        budget.Reset();
        Assert.Equal(2, granted.Count);
        await Task.WhenAll(waiting.Take(2)).WaitAsync(TimeSpan.FromSeconds(10));

        budget.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting[2]);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => budget.WaitAsync(ServerA, CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task Heartbeats_go_out_while_sends_wait_for_room()
    {
        using FakeGateway server = new();
        using GatewayClient gateway = new("token", DiscordIntents.Guilds, Json.Options, gatewayUri: server.Uri, useProxy: false);
        // The client's own first heartbeat waits the whole interval, so the wait for a heartbeat below is the one asked for
        gateway.FirstHeartbeatFraction = static () => 1.0;
        await gateway.ConnectAsync(CancellationToken.None);
        FakeConnection connection = await server.NextConnectionAsync();
        GatewayFrameLog log = GatewayFrameLog.Start(connection);
        await connection.HelloAsync(GatewayClient.MaxHeartbeatIntervalMs);
        await log.NextOpAsync(2);
        await connection.ReadyAsync("session-1", server.ResumeUrl);

        byte[] presence = Encoding.UTF8.GetBytes("""{"since":null,"activities":[],"status":"idle","afk":false}""");
        for (int i = 0; i < DiscordLimits.GatewaySendsUsedPerMinute; i++)
            await gateway.SendRawAsync(3, presence).WaitAsync(TimeSpan.FromSeconds(10));
        Task[] waiting = [gateway.SendRawAsync(3, presence), gateway.SendRawAsync(8, """{"guild_id":"5","query":"","limit":0}"""u8.ToArray(), new GatewayTicket(5, GatewayPriority.Client))];
        bool ended = false;
        try
        {
            Assert.Equal(2, gateway.SendsWaiting);
            Assert.Equal((DiscordLimits.GatewaySendsUsedPerMinute, DiscordLimits.GatewaySendsPerMinute - 10), gateway.GetSendWindow());

            // Discord asks for a heartbeat now: it goes out at once, past the sends waiting for room
            await connection.SendAsync("""{"op":1,"d":null}""");
            await log.NextOpAsync(1, timeoutMs: 5000);

            Assert.All(waiting, t => Assert.False(t.IsCompleted));
            Assert.Equal(2, gateway.SendsWaiting);

            // Disposing the client fails the sends still waiting for room; each result is read, none is left unobserved
            gateway.Dispose();
            ended = true;
            foreach (Task send in waiting)
                await Assert.ThrowsAsync<ObjectDisposedException>(() => send.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            if (!ended)
            {
                // A failed assertion above: the waiting sends are still ended and read, so none outlives the test
                gateway.Dispose();
                foreach (Task send in waiting)
                {
                    try { await send.WaitAsync(TimeSpan.FromSeconds(10)); }
                    catch (Exception) { /* the test has already failed */ }
                }
            }
        }
    }

    [Fact]
    public async Task A_hosted_clients_request_refused_by_a_full_queue_is_dropped_with_a_debug_log_and_the_client_stays_connected()
    {
        ConcurrentQueue<LogMessage> logs = new();
        await using HostRig rig = await HostRig.StartAsync(logger: new NativeLogger(LogLevel.Debug, logs.Enqueue));
        rig.Backend.GatewayFailure = new GatewaySendDroppedException("Server 10 already has 110 sends waiting.");
        using ClientWebSocket socket = await rig.ConnectAsync();
        await rig.IdentifyAsync(socket);
        await HostRig.ReceiveOpAsync(socket, 0);

        await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0}}""");
        await HostRig.WaitUntil(() => logs.Any(l => l.Message.StartsWith("Dropped a gateway request (op 8)", StringComparison.Ordinal)));
        await HostRig.SendAsync(socket, """{"op":1,"d":null}""");
        await HostRig.ReceiveOpAsync(socket, 11); // still connected

        LogMessage dropped = Assert.Single(logs, l => l.Message.StartsWith("Dropped a gateway request (op 8)", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Debug, dropped.Level);
        Assert.Contains("110 sends waiting", dropped.Message);
        Assert.Equal(WebSocketState.Open, socket.State);
    }

    [Fact]
    public async Task A_hosted_clients_heartbeat_is_answered_while_its_request_waits_for_its_turn()
    {
        await using HostRig rig = await HostRig.StartAsync();
        TaskCompletionSource turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Backend.GatewayWait = turn.Task; // the forwarded request waits until the test lets it go
        try
        {
            using ClientWebSocket socket = await rig.ConnectAsync();
            await rig.IdentifyAsync(socket);
            await HostRig.ReceiveOpAsync(socket, 0);

            await HostRig.SendAsync(socket, """{"op":8,"d":{"guild_id":"10","query":"","limit":0}}""");
            await HostRig.WaitUntil(() => !rig.Backend.GatewaySends.IsEmpty);
            await HostRig.SendAsync(socket, """{"op":1,"d":null}""");
            Task<JsonElement> ack = HostRig.ReceiveOpAsync(socket, 11);
            Task first = await Task.WhenAny(ack, Task.Delay(TimeSpan.FromSeconds(5)));

            Assert.Same(ack, first); // answered while the request still waits
            Assert.False(turn.Task.IsCompleted);
        }
        finally
        {
            // A failed check above must not leave the forwarded request waiting for a turn nobody gives
            turn.TrySetResult();
        }
    }
}

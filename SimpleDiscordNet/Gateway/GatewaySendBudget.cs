namespace SimpleDiscordNet.Gateway;

/// <summary>
/// The order a connection's send budget is handed out in when sends must wait: the bot's own first, then sends made
/// for hosted clients, then those of hosted clients in servers held back as heavy. Within one level the servers take turns.
/// </summary>
internal enum GatewayPriority
{
    /// <summary>What the library or the bot's owner sends: presence, the bot's member requests, SendRawAsync.</summary>
    Own = 0,

    /// <summary>A hosted client's request passed on for its server (voice state, member or soundboard request).</summary>
    Client = 1,

    /// <summary>A hosted client's request in a server that is held back (TrafficControl.GetStage is HeldBack or SlowMode).</summary>
    HeldBack = 2,
}

/// <summary>Who a gateway send is for (0 for no server) and how urgent it is, for the fair share of a connection's send budget.</summary>
internal readonly record struct GatewayTicket(ulong GuildId, GatewayPriority Priority)
{
    /// <summary>A send of the library or the bot's owner, for a server or for none.</summary>
    public static GatewayTicket Own(ulong guildId = 0) => new(guildId, GatewayPriority.Own);
}

/// <summary>
/// A gateway send was not queued, because its server already has the most sends waiting for the connection's send
/// limit. Nothing was sent. It is an InvalidOperationException, as the other reasons a send can't go out are.
/// </summary>
public sealed class GatewaySendDroppedException(string message) : InvalidOperationException(message);

/// <summary>
/// One connection's budget under Discord's send limit, handed out fairly. While there is room a send goes at once.
/// Sends that find no room wait in one queue per server for each priority; as room comes back they go out highest
/// priority first, and the servers within a priority take turns, so one busy server can't take a connection's whole
/// budget from the others on it. A server's queue holds a bounded number of sends; one more is refused.
/// Heartbeats, logins and resumes don't use it.
/// </summary>
/// <remarks>
/// Room taken with <see cref="ReserveAsync"/> is held from the moment it is given until the send goes out
/// (<see cref="Sent"/>), and then counts for a whole window from that moment; room for a send that never goes out
/// comes back with <see cref="GiveBack"/>. A send given room before a reconnect may go out on the new connection, so
/// <see cref="Reset"/> keeps the room still held: the sends of one connection never pass the limit in any window,
/// however long a send waited between getting room and going out.
/// </remarks>
internal sealed class GatewaySendBudget : IDisposable
{
    private static readonly TimeSpan MinimumWait = TimeSpan.FromMilliseconds(1);

    private readonly TimeProvider _time;
    private readonly int _limit;
    private readonly long _windowTicks;
    private readonly int _maxWaitingPerServer;
    private readonly Lock _lock = new();

    // When each send in the window went, oldest first, in TimeProvider timestamps
    private readonly Queue<long> _sent = new();

    // Room given with ReserveAsync to sends that haven't gone out yet (Sent) or been given back (GiveBack)
    private int _held;

    // Sends that found no room, one queue per server for each priority, and the order the servers take turns in
    private readonly Dictionary<ulong, ServerQueue>[] _waiting = [new(), new(), new()];
    private readonly LinkedList<ServerQueue>[] _turns = [new(), new(), new()];
    private int _waiterCount;
    private readonly ITimer _timer;
    private bool _disposed;

    /// <param name="limit">Sends allowed in one window.</param>
    /// <param name="window">The window the limit counts over.</param>
    /// <param name="maxWaitingPerServer">Sends one server may have waiting at one priority; one more is refused.</param>
    /// <param name="time">The clock; tests pass one they move themselves.</param>
    public GatewaySendBudget(int limit, TimeSpan window, int maxWaitingPerServer, TimeProvider? time = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxWaitingPerServer, 1);
        _time = time ?? TimeProvider.System;
        _limit = limit;
        _windowTicks = (long)(window.TotalSeconds * _time.TimestampFrequency);
        _maxWaitingPerServer = maxWaitingPerServer;
        // Made here, stopped, so it carries the creator's execution context and not a sender's
        _timer = _time.CreateTimer(static state => ((GatewaySendBudget)state!).OnTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Sends allowed in one window.</summary>
    public int Limit => _limit;

    /// <summary>Room taken in the current window: sends that went out in it, and room held for sends not out yet.</summary>
    public int Used
    {
        get
        {
            lock (_lock)
            {
                Prune(_time.GetTimestamp());
                return _sent.Count + _held;
            }
        }
    }

    /// <summary>Sends waiting for room.</summary>
    public int Waiting => Volatile.Read(ref _waiterCount);

    /// <summary>For tests: told each time a waiting send gets room, in the order they are handed out.</summary>
    internal Action<GatewayTicket>? Granted { get; set; }

    /// <summary>
    /// Takes room for one send that goes out as soon as it is given: it counts from the moment it is given. With room
    /// and nobody waiting it is taken at once and the ValueTask is already complete, so nothing is allocated. Otherwise
    /// the send waits its turn. Fails with GatewaySendDroppedException when the server's queue is full,
    /// ObjectDisposedException after Dispose, and is cancelled by ct.
    /// </summary>
    public ValueTask WaitAsync(GatewayTicket ticket, CancellationToken ct) => TakeAsync(ticket, hold: false, ct);

    /// <summary>
    /// Takes room for one send, as <see cref="WaitAsync"/> does, but holds it until the caller says what became of the
    /// send: exactly one call of <see cref="Sent"/> once it went out (it then counts from that moment), or of
    /// <see cref="GiveBack"/> when it never did.
    /// </summary>
    public ValueTask ReserveAsync(GatewayTicket ticket, CancellationToken ct) => TakeAsync(ticket, hold: true, ct);

    /// <summary>A send given room by <see cref="ReserveAsync"/> went out now: it counts for a whole window from now.</summary>
    public void Sent()
    {
        lock (_lock)
        {
            _held--;
            long now = _time.GetTimestamp();
            _sent.Enqueue(now);
            if (_disposed) return;
            // The room stays taken, but its window now ends at a known time, which the timer may have to wake for
            ArmLocked(now);
        }
    }

    /// <summary>A send given room by <see cref="ReserveAsync"/> never went out: its room goes to the sends waiting.</summary>
    public void GiveBack()
    {
        lock (_lock)
        {
            _held--;
            if (_disposed) return;
            long now = _time.GetTimestamp();
            DispatchLocked(now);
            ArmLocked(now);
        }
    }

    private ValueTask TakeAsync(GatewayTicket ticket, bool hold, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return ValueTask.FromCanceled(ct);
        lock (_lock)
        {
            if (_disposed) return ValueTask.FromException(new ObjectDisposedException(nameof(GatewayClient)));
            long now = _time.GetTimestamp();
            Prune(now);
            if (_waiterCount == 0 && _sent.Count + _held < _limit)
            {
                Take(hold, now);
                return ValueTask.CompletedTask;
            }

            int level = (int)ticket.Priority;
            if (_waiting[level].TryGetValue(ticket.GuildId, out ServerQueue? queue) && queue.Waiters.Count >= _maxWaitingPerServer)
            {
                string who = ticket.GuildId == 0 ? "the bot's sends for no server" : $"server {ticket.GuildId}";
                return ValueTask.FromException(new GatewaySendDroppedException(
                    $"The gateway send wasn't queued: {who} already has {_maxWaitingPerServer} sends waiting for room in the connection's send limit of {_limit}."));
            }
            if (queue is null)
            {
                queue = new ServerQueue(ticket.GuildId);
                _waiting[level][ticket.GuildId] = queue;
                _turns[level].AddLast(queue.Turn);
            }

            SendWaiter waiter = new(this, queue, ticket, hold);
            queue.Waiters.AddLast(waiter.Node);
            _waiterCount++;
            // Registered under the lock, so a grant can't read the registration while it is written. A token
            // cancelled meanwhile runs Cancel at once on this thread, which takes the lock again (Lock is reentrant)
            waiter.Watch(ct);
            DispatchLocked(now);
            ArmLocked(now);
            return new ValueTask(waiter.Task);
        }
    }

    /// <summary>Takes one unit of room: held until Sent or GiveBack, or counted from now.</summary>
    private void Take(bool hold, long now)
    {
        if (hold) _held++;
        else _sent.Enqueue(now);
    }

    /// <summary>
    /// A new connection: Discord counts its sends afresh, so the sends that went out on the old one no longer count
    /// and waiting sends may go at once. Room still held is kept: those sends haven't gone out, and will go out on the
    /// new connection.
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            _sent.Clear();
            if (_disposed) return;
            long now = _time.GetTimestamp();
            DispatchLocked(now);
            ArmLocked(now);
        }
    }

    /// <summary>Fails every waiting send with ObjectDisposedException; later sends fail the same way.</summary>
    public void Dispose()
    {
        List<SendWaiter> waiting = [];
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            for (int level = 0; level < _turns.Length; level++)
            {
                foreach (ServerQueue queue in _turns[level])
                {
                    waiting.AddRange(queue.Waiters);
                    queue.Waiters.Clear();
                }
                _turns[level].Clear();
                _waiting[level].Clear();
            }
            _waiterCount = 0;
            _timer.Dispose();
        }
        foreach (SendWaiter waiter in waiting)
            waiter.Fail(new ObjectDisposedException(nameof(GatewayClient)));
    }

    private void Prune(long now)
    {
        while (_sent.Count > 0 && now - _sent.Peek() >= _windowTicks)
            _sent.Dequeue();
    }

    /// <summary>Hands free room to waiting sends: highest priority first, servers taking turns within a priority.</summary>
    private void DispatchLocked(long now)
    {
        Prune(now);
        for (int level = 0; level < _turns.Length && _waiterCount > 0 && _sent.Count + _held < _limit; level++)
        {
            LinkedList<ServerQueue> turns = _turns[level];
            while (_sent.Count + _held < _limit && turns.First is { } turn)
            {
                SendWaiter waiter = turn.Value.Waiters.First!.Value;
                RemoveLocked(waiter);
                // A server with more waiting goes to the back of the line
                if (turn.List is not null)
                {
                    turns.Remove(turn);
                    turns.AddLast(turn);
                }
                Take(waiter.Hold, now);
                waiter.Grant();
                Granted?.Invoke(waiter.Ticket);
            }
        }
    }

    /// <summary>
    /// Wakes the dispatch when the oldest send leaves the window, while sends are waiting. Room that is only held has
    /// no time to wake for: it comes back through Sent (then this is armed) or GiveBack.
    /// </summary>
    private void ArmLocked(long now)
    {
        if (_waiterCount == 0 || _sent.Count == 0) return;
        long ticks = Math.Max(0, _sent.Peek() + _windowTicks - now);
        TimeSpan due = TimeSpan.FromSeconds(ticks / (double)_time.TimestampFrequency);
        _timer.Change(due < MinimumWait ? MinimumWait : due, Timeout.InfiniteTimeSpan);
    }

    private void OnTimer()
    {
        lock (_lock)
        {
            if (_disposed) return;
            long now = _time.GetTimestamp();
            DispatchLocked(now);
            ArmLocked(now);
        }
    }

    /// <summary>Takes a waiting send out of its server's queue, and the server out of the turns when nothing is left.</summary>
    private void RemoveLocked(SendWaiter waiter)
    {
        ServerQueue queue = waiter.Queue;
        queue.Waiters.Remove(waiter.Node);
        _waiterCount--;
        if (queue.Waiters.Count > 0) return;
        int level = (int)waiter.Ticket.Priority;
        _turns[level].Remove(queue.Turn);
        _waiting[level].Remove(queue.GuildId);
    }

    /// <summary>A waiting send's token was cancelled: it leaves its queue at once.</summary>
    private void Cancel(SendWaiter waiter, CancellationToken ct)
    {
        lock (_lock)
        {
            // Already given room, or failed by Dispose
            if (waiter.Node.List is null) return;
            RemoveLocked(waiter);
        }
        waiter.Cancelled(ct);
    }

    /// <summary>One server's waiting sends at one priority, and its place in that priority's turns.</summary>
    private sealed class ServerQueue
    {
        public ServerQueue(ulong guildId)
        {
            GuildId = guildId;
            Turn = new LinkedListNode<ServerQueue>(this);
        }

        public ulong GuildId { get; }
        public LinkedList<SendWaiter> Waiters { get; } = new();
        public LinkedListNode<ServerQueue> Turn { get; }
    }

    /// <summary>A send waiting for room. Its node is in its server's queue until it is given room, cancelled or failed.</summary>
    private sealed class SendWaiter
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly GatewaySendBudget _budget;
        private CancellationTokenRegistration _registration;

        public SendWaiter(GatewaySendBudget budget, ServerQueue queue, GatewayTicket ticket, bool hold)
        {
            _budget = budget;
            Queue = queue;
            Ticket = ticket;
            Hold = hold;
            Node = new LinkedListNode<SendWaiter>(this);
        }

        public ServerQueue Queue { get; }
        public GatewayTicket Ticket { get; }

        /// <summary>True for ReserveAsync: the room is held until Sent or GiveBack.</summary>
        public bool Hold { get; }
        public LinkedListNode<SendWaiter> Node { get; }
        public Task Task => _done.Task;

        public void Watch(CancellationToken ct)
        {
            if (ct.CanBeCanceled)
                _registration = ct.Register(static (state, token) => { SendWaiter waiter = (SendWaiter)state!; waiter._budget.Cancel(waiter, token); }, this);
        }

        // Unregister, not Dispose: Dispose waits for a running Cancel, which waits for the lock the caller holds
        public void Grant()
        {
            _registration.Unregister();
            _done.TrySetResult();
        }

        public void Fail(Exception ex)
        {
            _registration.Unregister();
            _done.TrySetException(ex);
        }

        public void Cancelled(CancellationToken ct) => _done.TrySetCanceled(ct);
    }
}

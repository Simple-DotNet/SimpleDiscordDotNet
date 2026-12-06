using System.Collections.Concurrent;
using SimpleDiscordNet.Core;

namespace SimpleDiscordNet.Rest;

/// <summary>
/// Rate limiter with bucket management, global limiting, and request queuing.
/// Ensures no messages are lost while respecting Discord's rate limits.
/// </summary>
internal sealed class RateLimiter : IRateLimitMonitor, IDisposable
{
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, RateLimitBucket> _buckets = new();
    private readonly ConcurrentDictionary<string, string> _routeToBucket = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastAccess = new();
    private readonly Timer _globalResetTimer;
    private readonly Timer _dispatchTimer;
    private readonly Timer _cleanupTimer;

    private const int GlobalLimit = DiscordLimits.GlobalRequestsPerSecond;
    private int _globalRemaining = GlobalLimit;
    private DateTimeOffset _globalResetAt;
    private readonly object _globalLock = new();

    // Fair share of the global limit. Calls that find no slot wait here, one queue per server for each priority;
    // when slots free up they go out highest priority first, and the servers within a priority take turns.
    private readonly Dictionary<ulong, Queue<GlobalWaiter>>[] _waiting = [new(), new(), new()];
    private readonly Queue<ulong>[] _turns = [new(), new(), new()];
    private int _waiterCount;
    private int _effectiveLimit = GlobalLimit;
    private bool _disposed; // set under _globalLock; read without it only for an early check

    private static readonly TimeSpan BucketEvictionAge = TimeSpan.FromMinutes(10);

    public RateLimiter(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _globalResetAt = _time.GetUtcNow().AddSeconds(1);

        _globalResetTimer = new Timer(_ => ResetGlobalLimit(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        _dispatchTimer = new Timer(_ => DispatchWaiting(), null, Timeout.Infinite, Timeout.Infinite);
        _cleanupTimer = new Timer(_ => CleanupUnusedBuckets(), null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
    }

    /// <summary>
    /// Acquire a slot for making a request to the specified route.
    /// This will queue the request if necessary and return when it's safe to proceed.
    /// A ValueTask, because it usually finishes at once: then no task object is created for each request.
    /// </summary>
    public ValueTask<RateLimitHandle> AcquireAsync(HttpMethod method, string route, CancellationToken ct)
        => AcquireAsync(method, route, RestTicket.ForRoute(route), ct);

    /// <summary>
    /// Like <see cref="AcquireAsync(HttpMethod, string, CancellationToken)"/>, with the server and priority the
    /// fair share uses when the global limit is reached.
    /// </summary>
    public async ValueTask<RateLimitHandle> AcquireAsync(HttpMethod method, string route, RestTicket ticket, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        RouteParts parts = RestRoute.Parse(route);

        // A bucket no reply has reached yet sends one call at a time: the first reply says its limit
        (RateLimitBucket bucket, FirstCall? first) = await GetBucketForCallAsync(method, parts, ct).ConfigureAwait(false);
        try
        {
            // The route's own limit first, which can mean a long wait; a global slot is only taken once the call can go,
            // so slots aren't held through that wait and used in a later second along with that second's own
            (DateTimeOffset windowEnd, _) = await bucket.AcquireSlotAsync(ct).ConfigureAwait(false);

            if (!IsGlobalExempt(route, parts))
            {
                try
                {
                    while (true)
                    {
                        DateTimeOffset globalWindowEnd = await WaitForGlobalLimitAsync(route, ticket, ct).ConfigureAwait(false);

                        // The route's slot counts in the window it was taken in. If that window ended while the call waited for
                        // a global slot, the call would go out in the next one without being counted there, so it takes a slot
                        // in the current window too. When that means waiting again, the global slot is given back first (it
                        // would be from an earlier second by the time the call goes), and a new one is taken after the wait.
                        if (windowEnd == DateTimeOffset.MinValue || _time.GetUtcNow() < windowEnd) break;
                        windowEnd = DateTimeOffset.MinValue; // spent with its window: nothing to give back from here on
                        (windowEnd, bool waited) = await bucket.AcquireSlotAsync(ct, () => GiveBackGlobal(globalWindowEnd)).ConfigureAwait(false);
                        if (!waited) break;
                    }
                }
                catch
                {
                    // The call won't go: the route's slot it took is given back while its window is still running
                    await bucket.GiveBackAsync(windowEnd).ConfigureAwait(false);
                    throw;
                }
            }

            return new RateLimitHandle(first ?? RateLimitBucket.NoLease);
        }
        catch
        {
            first?.Dispose(); // the call won't go: the next one waiting takes its place as the first
            throw;
        }
    }

    private long _applicationId; // read and written with Interlocked

    /// <summary>
    /// The bot's application ID once known, 0 before; set through TrafficControl.ApplicationId. With it, only
    /// interaction replies (/interactions routes and the bot's own /webhooks/{application ID}/{token} routes) skip the
    /// global limit; another webhook's calls with a token count toward it like every other call.
    /// </summary>
    internal ulong ApplicationId
    {
        get => (ulong)Interlocked.Read(ref _applicationId);
        set => Interlocked.Exchange(ref _applicationId, (long)value);
    }

    /// <summary>True when the call isn't bound to the global limit: Discord exempts interaction endpoints only.</summary>
    private bool IsGlobalExempt(string route, RouteParts parts)
        => parts.GlobalExempt && RestRoute.IsInteractionRoute(route, ApplicationId);

    // The first call in flight for each bucket no reply has reached yet, by bucket key
    private readonly ConcurrentDictionary<string, FirstCall> _firstCalls = new();

    /// <summary>
    /// The bucket for a call. When no reply has reached it yet, one call at a time goes: this one becomes the first
    /// (returned, to be disposed once its reply was read or it failed), or it waits for the first one in flight and
    /// looks again, since that reply may map the route to another bucket.
    /// </summary>
    private async ValueTask<(RateLimitBucket Bucket, FirstCall? First)> GetBucketForCallAsync(HttpMethod method, RouteParts parts, CancellationToken ct)
    {
        while (true)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
            RateLimitBucket bucket = GetBucket(method, parts, responseBucketId: null);
            if (bucket.Answered) return (bucket, null);

            FirstCall mine = new(this, bucket.BucketId);
            FirstCall first = _firstCalls.GetOrAdd(bucket.BucketId, mine);
            if (ReferenceEquals(first, mine))
            {
                // A reply may have come between the look and the add
                if (!bucket.Answered) return (bucket, mine);
                mine.Dispose();
                return (bucket, null);
            }
            await first.Done.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>The first call to a bucket no reply has reached. Disposing it lets the calls waiting for it go.</summary>
    private sealed class FirstCall(RateLimiter owner, string key) : IDisposable
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Done => _done.Task;

        public void Dispose()
        {
            owner._firstCalls.TryRemove(KeyValuePair.Create(key, this));
            _done.TrySetResult();
        }
    }

    /// <summary>
    /// Gives back a global slot a call took but won't use, while the second it was taken in is still the current one.
    /// A waiting call gets it.
    /// </summary>
    private void GiveBackGlobal(DateTimeOffset globalWindowEnd)
    {
        lock (_globalLock)
        {
            if (_disposed || _globalResetAt != globalWindowEnd || _globalRemaining >= _effectiveLimit) return;
            DateTimeOffset now = _time.GetUtcNow();
            if (now >= _globalResetAt) return;
            _globalRemaining++;
            if (_waiterCount > 0) ArmDispatchLocked(now);
        }
    }

    /// <summary>
    /// Update rate limit information from a response.
    /// </summary>
    public Task UpdateFromResponseAsync(HttpMethod method, string route, HttpResponseMessage response)
        => GetBucket(method, RestRoute.Parse(route), GetBucketId(response)).UpdateFromHeadersAsync(response);

    /// <summary>
    /// Handle a 429 response by updating the appropriate bucket and retrying.
    /// A global 429 stops every route, so it also pauses the global limiter.
    /// </summary>
    public async Task Handle429Async(HttpMethod method, string route, HttpResponseMessage response, CancellationToken ct)
    {
        RateLimitBucket bucket = GetBucket(method, RestRoute.Parse(route), GetBucketId(response));
        await bucket.Handle429Async(response, ct).ConfigureAwait(false);

        if (RateLimitBucket.IsGlobalLimit(response))
        {
            DateTimeOffset resumeAt = _time.GetUtcNow() + RateLimitBucket.GetRetryAfter(response);
            lock (_globalLock)
            {
                _globalRemaining = 0;
                if (resumeAt > _globalResetAt)
                {
                    _globalResetAt = resumeAt;
                }
            }
        }
    }

    private static string? GetBucketId(HttpResponseMessage response)
        => response.Headers.TryGetValues("X-RateLimit-Bucket", out IEnumerable<string>? values) ? values.FirstOrDefault() : null;

    /// <summary>
    /// Finds the bucket for a request. Discord scopes a limit to the bucket hash plus the top-level
    /// resource, so the hash is learned per route template and combined with the resource here.
    /// </summary>
    private RateLimitBucket GetBucket(HttpMethod method, RouteParts route, string? responseBucketId)
    {
        string template = route.Template;
        string templateKey = $"{method.Method} {template}";

        if (responseBucketId is not null)
        {
            _routeToBucket[templateKey] = responseBucketId;
        }

        string bucketId = responseBucketId ?? (_routeToBucket.TryGetValue(templateKey, out string? mapped) ? mapped : templateKey);
        string bucketKey = $"{bucketId}:{route.Major}";

        _lastAccess[bucketKey] = _time.GetUtcNow();
        return _buckets.GetOrAdd(bucketKey, static (key, arg) => new RateLimitBucket(key, arg.template, arg.time), (template, time: _time));
    }

    /// <inheritdoc />
    public IReadOnlyList<RateLimitBucketInfo> GetAllBuckets()
    {
        return _buckets.Values.Select(b => b.GetInfo()).ToList();
    }

    /// <inheritdoc />
    public RateLimitBucketInfo? GetBucket(string bucketId)
    {
        return _buckets.TryGetValue(bucketId, out var bucket) ? bucket.GetInfo() : null;
    }

    /// <inheritdoc />
    public IReadOnlyList<RateLimitBucketInfo> GetRateLimitedBuckets()
        => GetAllBuckets().Where(static b => b.IsRateLimited).ToList();

    /// <inheritdoc />
    public RateLimitBucketInfo? GetMostUtilizedBucket()
        => GetAllBuckets().MinBy(static b => b.RemainingPercentage);

    /// <inheritdoc />
    public long GetTotal429Count() => GetAllBuckets().Sum(static b => b.Total429s);

    /// <inheritdoc />
    public long GetTotalPreEmptiveWaits() => GetAllBuckets().Sum(static b => b.TotalWaits);

    /// <summary>
    /// The global limit in use: Discord's 50 a second, or this process's share of it with distributed sharding
    /// (SetGlobalShare), lowered while too many calls are refused (see SetGlobalLimitScale).
    /// </summary>
    internal int EffectiveGlobalLimit => Volatile.Read(ref _effectiveLimit);

    /// <summary>
    /// Lowers the global limit to a share of Discord's, for example 0.5 for 25 a second, to slow every call down.
    /// 1 puts it back. Used when many calls are refused, before Discord blocks the IP address.
    /// </summary>
    internal void SetGlobalLimitScale(double scale)
    {
        lock (_globalLock)
        {
            _scale = scale;
            ApplyLimitLocked();
        }
    }

    /// <summary>
    /// This process's share of the bot's global limit, from 0 (not included) to 1, set by distributed sharding: the
    /// coordinator splits Discord's 50 a second between the processes by the shards each runs. It combines with
    /// <see cref="SetGlobalLimitScale"/>: the limit is 50 × share × scale, at least 1 a second. 1 (the default) is the whole limit.
    /// More than 1 counts as 1. Throws ArgumentOutOfRangeException for 0, a negative value or NaN.
    /// </summary>
    internal void SetGlobalShare(double fraction)
    {
        if (double.IsNaN(fraction) || fraction <= 0)
            throw new ArgumentOutOfRangeException(nameof(fraction), fraction, "The share must be more than 0.");
        lock (_globalLock)
        {
            _share = Math.Min(fraction, 1);
            ApplyLimitLocked();
        }
    }

    private double _scale = 1; // SetGlobalLimitScale; under _globalLock
    private double _share = 1; // SetGlobalShare; under _globalLock

    private void ApplyLimitLocked()
    {
        int limit = Math.Clamp((int)Math.Round(GlobalLimit * _scale * _share), 1, GlobalLimit);
        _effectiveLimit = limit;
        _globalRemaining = Math.Min(_globalRemaining, limit);
    }

    /// <summary>For tests: told each time a waiting call gets a global slot, in the order they are handed out.</summary>
    internal Action<RestTicket>? Granted { get; set; }

    /// <summary>Calls waiting for a global slot.</summary>
    internal int GlobalWaiting => Volatile.Read(ref _waiterCount);

    // A ValueTask that finishes at once while there are free slots and nobody is waiting. Its result is the end of the
    // second the slot was taken in.
    private ValueTask<DateTimeOffset> WaitForGlobalLimitAsync(string route, RestTicket ticket, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RateLimitPreEmptiveWaitEvent waitEvent;
        ValueTask<DateTimeOffset> result;
        lock (_globalLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            DateTimeOffset now = _time.GetUtcNow();
            RefillLocked(now);
            if (_waiterCount == 0 && _globalRemaining > 0)
            {
                _globalRemaining--;
                return new ValueTask<DateTimeOffset>(_globalResetAt);
            }

            // Built here, raised after the lock is let go (a handler may call back into the limiter, or be slow). The
            // route is redacted: a webhook route holds its token, and the event goes to the app's own handlers.
            waitEvent = new RateLimitPreEmptiveWaitEvent
            {
                BucketId = "global",
                Route = RestRoute.Redact(route),
                Remaining = _globalRemaining,
                Limit = _effectiveLimit,
                ResetAt = _globalResetAt,
                WaitDuration = _globalResetAt > now ? _globalResetAt - now : TimeSpan.Zero,
                IsGlobal = true,
                Timestamp = now
            };

            GlobalWaiter waiter = new(this, ticket, QueueOf(ticket.Priority));
            if (!_waiting[waiter.Queue].TryGetValue(ticket.GuildId, out Queue<GlobalWaiter>? queue))
            {
                queue = new Queue<GlobalWaiter>();
                _waiting[waiter.Queue][ticket.GuildId] = queue;
                _turns[waiter.Queue].Enqueue(ticket.GuildId);
            }
            queue.Enqueue(waiter);
            waiter.Queued = true;
            _waiterCount++;
            // Registered once queued: a token cancelled now runs the callback here, on this thread, and the lock is
            // re-entrant, so the waiter is taken out again at once
            waiter.Register(ct);
            if (_waiterCount > 0) ArmDispatchLocked(now);
            result = new ValueTask<DateTimeOffset>(waiter.Task);
        }

        RateLimitEventManager.RaisePreEmptiveWait(waitEvent);
        return result;
    }

    /// <summary>
    /// The queue for a priority. A value outside the enum (a cast such as (RestPriority)7) waits as Normal rather than
    /// failing: TrafficControl refuses one, and this keeps any other caller from breaking the waiting calls.
    /// </summary>
    private static int QueueOf(RestPriority priority)
        => priority is RestPriority.High or RestPriority.Normal or RestPriority.Low ? (int)priority : (int)RestPriority.Normal;

    /// <summary>Takes a cancelled call out of its queue at once, so it holds no place and no count.</summary>
    private void RemoveWaiter(GlobalWaiter waiter)
    {
        lock (_globalLock)
        {
            if (!waiter.Queued) return;
            waiter.Queued = false;
            _waiterCount--;

            Dictionary<ulong, Queue<GlobalWaiter>> byServer = _waiting[waiter.Queue];
            ulong guildId = waiter.Ticket.GuildId;
            if (!byServer.TryGetValue(guildId, out Queue<GlobalWaiter>? queue)) return;
            for (int i = queue.Count; i > 0; i--)
            {
                GlobalWaiter next = queue.Dequeue();
                if (!ReferenceEquals(next, waiter)) queue.Enqueue(next);
            }
            if (queue.Count > 0) return;

            // The server has nobody else waiting: it loses its turn too
            byServer.Remove(guildId);
            Queue<ulong> turns = _turns[waiter.Queue];
            for (int i = turns.Count; i > 0; i--)
            {
                ulong next = turns.Dequeue();
                if (next != guildId) turns.Enqueue(next);
            }
        }
    }

    private void RefillLocked(DateTimeOffset now)
    {
        if (now >= _globalResetAt)
        {
            _globalRemaining = _effectiveLimit;
            _globalResetAt = now.AddSeconds(1);
        }
    }

    private void ArmDispatchLocked(DateTimeOffset now)
    {
        TimeSpan due = _globalRemaining > 0 ? TimeSpan.Zero : _globalResetAt - now;
        _dispatchTimer.Change(due < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : due, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Hands free slots to waiting calls: highest priority first, servers taking turns within a priority.</summary>
    private void DispatchWaiting()
    {
        lock (_globalLock)
        {
            if (_waiterCount == 0) return;
            DateTimeOffset now = _time.GetUtcNow();
            RefillLocked(now);

            for (int priority = 0; priority < _turns.Length && _globalRemaining > 0; priority++)
            {
                Queue<ulong> turns = _turns[priority];
                while (_globalRemaining > 0 && turns.TryDequeue(out ulong guildId))
                {
                    Queue<GlobalWaiter> queue = _waiting[priority][guildId];
                    GlobalWaiter waiter = queue.Dequeue();
                    waiter.Queued = false;
                    _waiterCount--;
                    if (queue.Count > 0) turns.Enqueue(guildId);
                    else _waiting[priority].Remove(guildId);

                    // A cancelled call gives its slot to the next one
                    if (waiter.TryGrant(_globalResetAt))
                    {
                        _globalRemaining--;
                        Granted?.Invoke(waiter.Ticket);
                    }
                }
            }

            if (_waiterCount > 0) ArmDispatchLocked(now);
        }
    }

    private void ResetGlobalLimit()
    {
        lock (_globalLock)
        {
            DateTimeOffset now = _time.GetUtcNow();
            if (now < _globalResetAt) return;
            _globalRemaining = _effectiveLimit;
            _globalResetAt = now.AddSeconds(1);
        }
        DispatchWaiting();
    }

    /// <summary>
    /// A call waiting for a global slot. Cancelling it ends the wait at once and takes it out of its queue; disposing
    /// the limiter fails it with ObjectDisposedException.
    /// </summary>
    private sealed class GlobalWaiter(RateLimiter owner, RestTicket ticket, int queue)
    {
        private readonly TaskCompletionSource<DateTimeOffset> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenRegistration _registration;
        private CancellationToken _token;

        public RestTicket Ticket { get; } = ticket;

        /// <summary>The priority queue it waits in.</summary>
        public int Queue { get; } = queue;

        /// <summary>True while it is in its queue. Changed only under the limiter's lock.</summary>
        public bool Queued { get; set; }

        /// <summary>Finishes with the end of the second its slot was handed out in.</summary>
        public Task<DateTimeOffset> Task => _done.Task;

        public void Register(CancellationToken ct)
        {
            _token = ct;
            if (ct.CanBeCanceled)
                _registration = ct.Register(static state => ((GlobalWaiter)state!).Cancel(), this);
        }

        // Called under the limiter's lock. Unregister, not Dispose: Dispose waits for a running callback, and the
        // callback needs that lock, so it would wait forever. A callback already running only finds it granted.
        public bool TryGrant(DateTimeOffset windowEnd)
        {
            _registration.Unregister();
            return _done.TrySetResult(windowEnd);
        }

        public void Fail(Exception error)
        {
            _registration.Unregister();
            _done.TrySetException(error);
        }

        private void Cancel()
        {
            owner.RemoveWaiter(this);
            _done.TrySetCanceled(_token);
        }
    }

    private void CleanupUnusedBuckets()
    {
        DateTimeOffset cutoff = _time.GetUtcNow() - BucketEvictionAge;

        DateTimeOffset now = _time.GetUtcNow();
        var candidates = _lastAccess.Where(kvp => kvp.Value < cutoff).Select(kvp => kvp.Key).ToList();

        foreach (string bucketKey in candidates)
        {
            // A bucket whose limit still holds (a long 429 wait, say) stays, or the next call would find a new bucket
            // that limits nothing and go at once
            if (_buckets.TryGetValue(bucketKey, out RateLimitBucket? bucket) && bucket.HoldsLimitAt(now)) continue;
            if (_lastAccess.TryGetValue(bucketKey, out DateTimeOffset ts) && ts < cutoff)
            {
                _buckets.TryRemove(bucketKey, out _);
                _lastAccess.TryRemove(bucketKey, out _);
            }
        }

        // A route's learned bucket hash goes once no bucket with that hash is left, so routes seen once (raw calls,
        // for example) don't stay in memory. A route used again learns its hash from its next reply.
        HashSet<string> live = new(StringComparer.Ordinal);
        foreach (string bucketKey in _buckets.Keys)
        {
            int colon = bucketKey.LastIndexOf(':');
            live.Add(colon >= 0 ? bucketKey[..colon] : bucketKey);
        }
        foreach (KeyValuePair<string, string> mapping in _routeToBucket)
        {
            if (!live.Contains(mapping.Value)) _routeToBucket.TryRemove(mapping);
        }
    }

    /// <summary>For tests: the number of routes whose bucket hash is remembered.</summary>
    internal int LearnedRoutes => _routeToBucket.Count;

    /// <summary>For tests: runs the cleanup the timer runs every five minutes.</summary>
    internal void CleanupForTests() => CleanupUnusedBuckets();

    /// <summary>
    /// For tests: runs what the one-second timers run (the global refill and the hand-out to waiting calls), so a test
    /// that moves the clock sees the result at once instead of waiting for a real second to pass.
    /// </summary>
    internal void RunTimersForTests()
    {
        ResetGlobalLimit();
        DispatchWaiting();
    }

    /// <summary>
    /// Stops the limiter. Calls waiting for a global slot fail with ObjectDisposedException, and so do later calls,
    /// so nothing waits forever for a slot that would never be handed out.
    /// </summary>
    public void Dispose()
    {
        List<GlobalWaiter> waiting = [];
        lock (_globalLock)
        {
            if (_disposed) return;
            _disposed = true;
            for (int priority = 0; priority < _waiting.Length; priority++)
            {
                foreach (Queue<GlobalWaiter> queue in _waiting[priority].Values)
                {
                    while (queue.TryDequeue(out GlobalWaiter? waiter))
                    {
                        waiter.Queued = false;
                        waiting.Add(waiter);
                    }
                }
                _waiting[priority].Clear();
                _turns[priority].Clear();
            }
            _waiterCount = 0;
        }

        _cleanupTimer.Dispose();
        _globalResetTimer.Dispose();
        _dispatchTimer.Dispose();

        ObjectDisposedException error = new(nameof(RateLimiter), "The bot's REST client was disposed while this call waited for a slot.");
        foreach (GlobalWaiter waiter in waiting) waiter.Fail(error);
        // Calls waiting for a new route's first reply look again, and find the limiter disposed
        foreach (FirstCall first in _firstCalls.Values) first.Dispose();
    }
}

/// <summary>
/// Handle returned from acquiring a rate limit slot. Dispose it once the call's reply was read (or the call failed):
/// for the first call to a route no reply has reached yet, that lets the calls waiting for it go.
/// </summary>
internal sealed class RateLimitHandle : IDisposable
{
    private readonly IDisposable _bucketLease;

    internal RateLimitHandle(IDisposable bucketLease)
    {
        _bucketLease = bucketLease;
    }

    public void Dispose()
    {
        _bucketLease.Dispose();
    }
}

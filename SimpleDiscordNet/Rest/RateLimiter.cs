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
        if (!RestRoute.IsGlobalLimitExempt(route))
        {
            await WaitForGlobalLimitAsync(route, ticket, ct).ConfigureAwait(false);
        }

        RateLimitBucket bucket = GetBucket(method, route, responseBucketId: null);
        IDisposable bucketLease = await bucket.AcquireAsync(ct).ConfigureAwait(false);

        return new RateLimitHandle(bucketLease);
    }

    /// <summary>
    /// Update rate limit information from a response.
    /// </summary>
    public Task UpdateFromResponseAsync(HttpMethod method, string route, HttpResponseMessage response)
        => GetBucket(method, route, GetBucketId(response)).UpdateFromHeadersAsync(response);

    /// <summary>
    /// Handle a 429 response by updating the appropriate bucket and retrying.
    /// A global 429 stops every route, so it also pauses the global limiter.
    /// </summary>
    public async Task Handle429Async(HttpMethod method, string route, HttpResponseMessage response, CancellationToken ct)
    {
        RateLimitBucket bucket = GetBucket(method, route, GetBucketId(response));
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
    private RateLimitBucket GetBucket(HttpMethod method, string route, string? responseBucketId)
    {
        string template = RestRoute.GetTemplate(route);
        string templateKey = $"{method.Method} {template}";

        if (responseBucketId is not null)
        {
            _routeToBucket[templateKey] = responseBucketId;
        }

        string bucketId = responseBucketId ?? (_routeToBucket.TryGetValue(templateKey, out string? mapped) ? mapped : templateKey);
        string bucketKey = $"{bucketId}:{RestRoute.GetMajorParameter(route)}";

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
    /// The global limit in use: Discord's 50 a second, lowered while too many calls are refused (see SetGlobalLimitScale).
    /// </summary>
    internal int EffectiveGlobalLimit => Volatile.Read(ref _effectiveLimit);

    /// <summary>
    /// Lowers the global limit to a share of Discord's, for example 0.5 for 25 a second, to slow every call down.
    /// 1 puts it back. Used when many calls are refused, before Discord blocks the IP address.
    /// </summary>
    internal void SetGlobalLimitScale(double scale)
    {
        int limit = Math.Clamp((int)Math.Round(GlobalLimit * scale), 1, GlobalLimit);
        lock (_globalLock)
        {
            _effectiveLimit = limit;
            _globalRemaining = Math.Min(_globalRemaining, limit);
        }
    }

    /// <summary>For tests: told each time a waiting call gets a global slot, in the order they are handed out.</summary>
    internal Action<RestTicket>? Granted { get; set; }

    /// <summary>Calls waiting for a global slot.</summary>
    internal int GlobalWaiting => Volatile.Read(ref _waiterCount);

    // A ValueTask that finishes at once while there are free slots and nobody is waiting
    private ValueTask WaitForGlobalLimitAsync(string route, RestTicket ticket, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_globalLock)
        {
            DateTimeOffset now = _time.GetUtcNow();
            RefillLocked(now);
            if (_waiterCount == 0 && _globalRemaining > 0)
            {
                _globalRemaining--;
                return ValueTask.CompletedTask;
            }

            RateLimitEventManager.RaisePreEmptiveWait(new RateLimitPreEmptiveWaitEvent
            {
                BucketId = "global",
                Route = route,
                Remaining = _globalRemaining,
                Limit = _effectiveLimit,
                ResetAt = _globalResetAt,
                WaitDuration = _globalResetAt > now ? _globalResetAt - now : TimeSpan.Zero,
                IsGlobal = true,
                Timestamp = now
            });

            GlobalWaiter waiter = new(ticket, ct);
            int priority = (int)ticket.Priority;
            if (!_waiting[priority].TryGetValue(ticket.GuildId, out Queue<GlobalWaiter>? queue))
            {
                queue = new Queue<GlobalWaiter>();
                _waiting[priority][ticket.GuildId] = queue;
                _turns[priority].Enqueue(ticket.GuildId);
            }
            queue.Enqueue(waiter);
            _waiterCount++;
            ArmDispatchLocked(now);
            return new ValueTask(waiter.Task);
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
                    _waiterCount--;
                    if (queue.Count > 0) turns.Enqueue(guildId);
                    else _waiting[priority].Remove(guildId);

                    // A cancelled call gives its slot to the next one
                    if (waiter.TryGrant())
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

    /// <summary>A call waiting for a global slot. Cancelling it ends the wait at once.</summary>
    private sealed class GlobalWaiter
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenRegistration _registration;

        public GlobalWaiter(RestTicket ticket, CancellationToken ct)
        {
            Ticket = ticket;
            if (ct.CanBeCanceled)
                _registration = ct.Register(static state => ((GlobalWaiter)state!).Cancel(), this);
        }

        public RestTicket Ticket { get; }

        public Task Task => _done.Task;

        public bool TryGrant()
        {
            _registration.Dispose();
            return _done.TrySetResult();
        }

        private void Cancel() => _done.TrySetCanceled();
    }

    private void CleanupUnusedBuckets()
    {
        DateTimeOffset cutoff = _time.GetUtcNow() - BucketEvictionAge;

        var candidates = _lastAccess.Where(kvp => kvp.Value < cutoff).Select(kvp => kvp.Key).ToList();

        foreach (string bucketKey in candidates)
        {
            if (_lastAccess.TryGetValue(bucketKey, out DateTimeOffset ts) && ts < cutoff)
            {
                _buckets.TryRemove(bucketKey, out _);
                _lastAccess.TryRemove(bucketKey, out _);
            }
        }

    }

    public void Dispose()
    {
        _cleanupTimer.Dispose();
        _globalResetTimer.Dispose();
        _dispatchTimer.Dispose();
    }
}

/// <summary>
/// Handle returned from acquiring a rate limit slot.
/// Disposing releases the acquired slot back to the bucket.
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

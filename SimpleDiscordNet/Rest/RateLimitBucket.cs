using System.Globalization;

namespace SimpleDiscordNet.Rest;

/// <summary>
/// Represents a Discord rate limit bucket with request tracking and queuing.
/// A bucket limits nothing until Discord's headers (or a 429) say what its limit is, because many routes never send
/// one (the limiter sends only one call at a time to a bucket no reply has reached yet, see <see cref="Answered"/>).
/// From then on it lets <c>limit</c> calls through per window. When a window ends it starts the next one itself,
/// once, and assumes it lasts as long as the longest window Discord has reported (in a reply that wasn't a 429), until a
/// reply says otherwise. A reply within the current window can only lower the calls left, never raise them: calls still
/// on their way were counted here but not yet by Discord when it answered. A reply that starts a new window is taken as it is.
/// A reply that resets much earlier than the current window ends (a slow reply from the window before) doesn't move the
/// end of the current window.
/// </summary>
internal sealed class RateLimitBucket
{
    private static readonly TimeSpan DefaultWindow = TimeSpan.FromSeconds(1);

    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly TimeProvider _time;

    public string BucketId { get; }
    public string Route { get; }

    private int _limit = 1;
    private int _remaining = 1;
    private DateTimeOffset _resetAt = DateTimeOffset.MinValue;
    private TimeSpan _window; // the longest window Discord reported; zero until one is
    private volatile bool _known; // true once Discord's headers or a 429 gave this bucket a limit
    private volatile bool _replied; // true once any reply (or a 429) reached this bucket
    private bool _isGlobal;

    private long _totalRequests;
    private long _totalWaits;
    private long _total429s;

    public RateLimitBucket(string bucketId, string route, TimeProvider time)
    {
        BucketId = bucketId;
        Route = route;
        _time = time;
    }

    /// <summary>The lease a bucket slot gives: there is nothing to give back, since a slot is spent once the call goes.</summary>
    internal static IDisposable NoLease => NoOpDisposable.Instance;

    /// <summary>
    /// True once a reply reached this bucket, with or without a limit in it. Until then the limiter lets one call through
    /// at a time (see RateLimiter), so a burst of first calls on a new route can't all go before Discord says its limit.
    /// </summary>
    internal bool Answered => _replied || _known;

    /// <summary>
    /// True while a limit Discord gave still holds: a window (or a 429's wait) that hasn't ended. Also true while the
    /// bucket is in use at this moment. The limiter doesn't drop such a bucket as unused, however long ago it was last
    /// asked for, so a call made during a long 429 wait still waits for it.
    /// </summary>
    internal bool HoldsLimitAt(DateTimeOffset now)
    {
        if (!_semaphore.Wait(0)) return true;
        try
        {
            return _known && now < _resetAt;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async ValueTask<IDisposable> AcquireAsync(CancellationToken ct)
    {
        await AcquireSlotAsync(ct).ConfigureAwait(false);
        return NoOpDisposable.Instance;
    }

    /// <summary>
    /// Takes a slot, waiting for the next window when this one has none left. Returns the end of the window the slot
    /// counts in (<see cref="DateTimeOffset.MinValue"/> while the bucket limits nothing), and whether it had to wait.
    /// <paramref name="beforeWait"/> runs once, just before the first wait, if there is one.
    /// </summary>
    internal async ValueTask<(DateTimeOffset WindowEnd, bool Waited)> AcquireSlotAsync(CancellationToken ct, Action? beforeWait = null)
    {
        bool waited = false;
        while (true)
        {
            await _semaphore.WaitAsync(ct).ConfigureAwait(false);
            TimeSpan waitDelay;
            RateLimitPreEmptiveWaitEvent waitEvent;
            try
            {
                DateTimeOffset now = _time.GetUtcNow();

                // A window that has ended starts the next one once: the reset moves on, so later calls in it don't refill again
                if (_known && now >= _resetAt)
                {
                    _remaining = _limit > 0 ? _limit : 1;
                    _resetAt = now + (_window > TimeSpan.Zero ? _window : DefaultWindow);
                }

                if (!_known || _remaining > 0)
                {
                    if (_known) _remaining--;
                    _totalRequests++;
                    return (_known ? _resetAt : DateTimeOffset.MinValue, waited);
                }

                waitDelay = _resetAt - now;
                _totalWaits++;

                waitEvent = new RateLimitPreEmptiveWaitEvent
                {
                    BucketId = BucketId,
                    Route = Route,
                    Remaining = _remaining,
                    Limit = _limit,
                    ResetAt = _resetAt,
                    WaitDuration = waitDelay,
                    IsGlobal = _isGlobal,
                    Timestamp = now
                };
            }
            finally
            {
                _semaphore.Release();
            }

            // Raised once the bucket is free, so a handler that makes a call, or is slow, doesn't hold this bucket's calls up
            RateLimitEventManager.RaisePreEmptiveWait(waitEvent);
            if (!waited) beforeWait?.Invoke();
            waited = true;
            await Task.Delay(waitDelay, _time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Gives back a slot taken for a call that won't go after all (its wait for a global slot was cancelled, say).
    /// Only while the window the slot was taken in is still the current one: a slot from an earlier window is spent.
    /// </summary>
    internal async ValueTask GiveBackAsync(DateTimeOffset windowEnd)
    {
        if (windowEnd == DateTimeOffset.MinValue) return; // the bucket limited nothing when it was taken
        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_known && _resetAt == windowEnd && _time.GetUtcNow() < _resetAt && _remaining < _limit)
            {
                _remaining++;
                _totalRequests--;
            }
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task UpdateFromHeadersAsync(HttpResponseMessage response)
    {
        RateLimitBucketUpdateEvent? updated = null;
        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            _replied = true;
            DateTimeOffset now = _time.GetUtcNow();
            bool wasUpdated = false;

            // Reset-After is relative, so it isn't affected by clock differences with Discord
            DateTimeOffset? replyReset = null;
            if (TryGetSeconds(response, "X-RateLimit-Reset-After", out double resetAfterSeconds))
            {
                replyReset = now + TimeSpan.FromSeconds(resetAfterSeconds);
            }
            else if (TryGetDouble(response, "X-RateLimit-Reset", out double resetTimestamp) && double.IsFinite(resetTimestamp))
            {
                // Read as seconds from now, kept within the same bounds as Reset-After
                double fromNow = Math.Clamp(resetTimestamp - now.ToUnixTimeMilliseconds() / 1000.0, 0, MaxWaitSeconds);
                replyReset = now + TimeSpan.FromSeconds(fromNow);
            }

            // The reply starts a new window when no window is running here, or when it resets well after the current
            // one ends (a window's reset is at least one window length after the one before it). Otherwise it is from
            // the current window, and calls sent since Discord counted are still on their way.
            TimeSpan halfWindow = (_window > TimeSpan.Zero ? _window : DefaultWindow) / 2;
            bool newWindow = !_known || now >= _resetAt || (replyReset is { } reset && reset > _resetAt + halfWindow);

            // A reply that resets more than half a window before the current window ends is from the window before (it was
            // slow): it says nothing about this window, neither when it ends nor how many calls are left in it
            bool staleReply = !newWindow && replyReset is { } staleReset && staleReset < _resetAt - halfWindow;

            if (response.Headers.TryGetValues("X-RateLimit-Limit", out var limitValues))
            {
                using var enumerator = limitValues.GetEnumerator();
                if (enumerator.MoveNext() && int.TryParse(enumerator.Current.AsSpan(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int limit))
                {
                    _limit = limit;
                    wasUpdated = true;
                }
            }

            if (response.Headers.TryGetValues("X-RateLimit-Remaining", out var remainingValues))
            {
                using var enumerator = remainingValues.GetEnumerator();
                if (!staleReply && enumerator.MoveNext() && int.TryParse(enumerator.Current.AsSpan(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int remaining))
                {
                    // Within the current window a late reply can't raise the count: Discord hadn't seen the calls
                    // still on their way, which this bucket already counted. A stale reply (see above) changes nothing:
                    // its count is of the window before.
                    _remaining = newWindow ? remaining : Math.Min(_remaining, remaining);
                    wasUpdated = true;
                }
            }

            if (replyReset is { } replyResetAt && !staleReply)
            {
                // A reply from the window before says nothing about when this one ends, and taking it would let a new window
                // start early and pass more than the limit, so it is left out (staleReply). A reply that starts a new
                // window is taken as it is.
                _resetAt = replyResetAt;
                wasUpdated = true;
            }

            if (wasUpdated)
            {
                // The longest time to a reset seen is the window's length, for windows that end with no reply to say so.
                // A 429's reset is the wait it asks for, not a window, so it doesn't lengthen it.
                _known = true;
                if ((int)response.StatusCode != 429 && _resetAt - now > _window) _window = _resetAt - now;
            }

            _isGlobal = false;
            if (response.Headers.TryGetValues("X-RateLimit-Global", out var globalValues))
            {
                using var enumerator = globalValues.GetEnumerator();
                if (enumerator.MoveNext())
                {
                    _isGlobal = enumerator.Current.AsSpan().Equals("true", StringComparison.Ordinal);
                }
            }

            if (wasUpdated)
            {
                updated = new RateLimitBucketUpdateEvent
                {
                    BucketId = BucketId,
                    Route = Route,
                    Limit = _limit,
                    Remaining = _remaining,
                    ResetAt = _resetAt,
                    IsGlobal = _isGlobal,
                    Timestamp = now
                };
            }
        }
        finally
        {
            _semaphore.Release();
        }

        if (updated is not null) RateLimitEventManager.RaiseBucketUpdated(updated);
    }

    public async Task Handle429Async(HttpResponseMessage response, CancellationToken ct)
    {
        RateLimitHitEvent hit;
        await _semaphore.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _total429s++;
            _replied = true;
            DateTimeOffset now = _time.GetUtcNow();

            TimeSpan retryAfter = GetRetryAfter(response);
            bool isGlobal = IsGlobalLimit(response);

            _resetAt = now + retryAfter > _resetAt ? now + retryAfter : _resetAt;
            _remaining = 0;
            _known = true;
            _isGlobal = isGlobal;

            hit = new RateLimitHitEvent
            {
                BucketId = BucketId,
                Route = Route,
                Limit = _limit,
                ResetAt = _resetAt,
                RetryAfter = retryAfter,
                IsGlobal = isGlobal,
                Total429Count = _total429s,
                Timestamp = now
            };
        }
        finally
        {
            _semaphore.Release();
        }

        RateLimitEventManager.RaiseHit(hit);
    }

    /// <summary>
    /// The longest wait a header is taken to ask for, an hour. A server that sends more (or a value that isn't a
    /// number, such as NaN or Infinity, or a negative one) can't stall calls longer than this or make them throw.
    /// </summary>
    internal const double MaxWaitSeconds = 3600;

    /// <summary>The wait a 429 asks for, from Retry-After, between 0 and an hour; 1 second when it is missing or not a number.</summary>
    internal static TimeSpan GetRetryAfter(HttpResponseMessage response)
        => TryGetSeconds(response, "Retry-After", out double seconds) ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(1);

    /// <summary>A header's seconds, kept between 0 and <see cref="MaxWaitSeconds"/>. False when it is missing, NaN or infinite.</summary>
    private static bool TryGetSeconds(HttpResponseMessage response, string header, out double seconds)
    {
        if (!TryGetDouble(response, header, out seconds) || !double.IsFinite(seconds))
        {
            seconds = 0;
            return false;
        }
        seconds = Math.Clamp(seconds, 0, MaxWaitSeconds);
        return true;
    }

    internal static bool IsGlobalLimit(HttpResponseMessage response)
        => response.Headers.TryGetValues("X-RateLimit-Global", out IEnumerable<string>? values)
           && string.Equals(values.FirstOrDefault(), "true", StringComparison.OrdinalIgnoreCase);

    private static bool TryGetDouble(HttpResponseMessage response, string header, out double value)
    {
        value = 0;
        return response.Headers.TryGetValues(header, out IEnumerable<string>? values)
               && double.TryParse(values.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    public RateLimitBucketInfo GetInfo()
    {
        return new RateLimitBucketInfo
        {
            BucketId = BucketId,
            Route = Route,
            Limit = _limit,
            Remaining = _remaining,
            ResetAt = _resetAt,
            IsGlobal = _isGlobal,
            TotalRequests = _totalRequests,
            TotalWaits = _totalWaits,
            Total429s = _total429s,
            Timestamp = _time.GetUtcNow()
        };
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }
}

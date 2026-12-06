namespace SimpleDiscordNet.Sharding;

/// <summary>
/// Paces gateway identifies. Discord allows max_concurrency identifies every 5 seconds, grouped by
/// shard id modulo max_concurrency. This covers the shards in one process. Workers of a cluster also ask the
/// coordinator for a permit after this limiter's turn (see <see cref="DistributedWorker.IdentifyPermit"/>); without a
/// coordinator's answer they can still collide, which Discord answers with an invalid session that is retried.
/// The spacing is measured on the monotonic clock (<see cref="TimeProvider.GetTimestamp"/>), so a change of the
/// system's wall clock doesn't lengthen or shorten a wait.
/// </summary>
internal sealed class IdentifyRateLimiter
{
    private static readonly TimeSpan IdentifyInterval = TimeSpan.FromSeconds(5);

    private readonly TimeSpan _interval; // the spacing of one bucket's turns: Discord's 5 seconds, unless a test gives another
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim[] _gates;

    // Monotonic timestamps (TimeProvider.GetTimestamp), so they can be read without a torn value while a bucket is being updated
    private readonly long[] _nextIdentify;

    /// <param name="maxConcurrency">Discord's max_concurrency for the bot token.</param>
    /// <param name="time">Clock, replaceable in tests.</param>
    /// <remarks>A limiter that replaces another one is made with <see cref="Replace"/>, which passes the wait on.</remarks>
    public IdentifyRateLimiter(int maxConcurrency, TimeProvider? time = null)
        : this(maxConcurrency, time ?? TimeProvider.System, TimeSpan.Zero)
    {
    }

    /// <param name="maxConcurrency">Discord's max_concurrency for the bot token.</param>
    /// <param name="time">Clock, replaceable in tests.</param>
    /// <param name="initialWait">No identify starts until this much time has passed (none when zero or negative).</param>
    /// <param name="interval">The spacing of one bucket's turns; Discord's 5 seconds when null. Tests give a shorter one.</param>
    internal IdentifyRateLimiter(int maxConcurrency, TimeProvider time, TimeSpan initialWait, TimeSpan? interval = null)
    {
        _interval = interval ?? IdentifyInterval;
        int buckets = Math.Max(1, maxConcurrency);
        MaxConcurrency = buckets;
        _time = time;
        _gates = new SemaphoreSlim[buckets];
        _nextIdentify = new long[buckets];
        long start = _time.GetTimestamp() + ToTimestampTicks(initialWait > TimeSpan.Zero ? initialWait : TimeSpan.Zero);
        for (int i = 0; i < buckets; i++)
        {
            _gates[i] = new SemaphoreSlim(1, 1);
            _nextIdentify[i] = start;
        }
    }

    /// <summary>The number of identify buckets, Discord's max_concurrency.</summary>
    public int MaxConcurrency { get; }

    /// <summary>
    /// How long until every bucket may identify again: the longest wait any bucket still has, or zero.
    /// </summary>
    public TimeSpan RemainingWait
    {
        get
        {
            long latest = 0;
            for (int i = 0; i < _nextIdentify.Length; i++)
            {
                latest = Math.Max(latest, Interlocked.Read(ref _nextIdentify[i]));
            }
            long now = _time.GetTimestamp();
            return latest > now ? _time.GetElapsedTime(now, latest) : TimeSpan.Zero;
        }
    }

    /// <summary>
    /// A limiter for another max_concurrency that starts with this one's <see cref="RemainingWait"/>, so identifies
    /// already sent through this one still count toward Discord's window.
    /// </summary>
    public IdentifyRateLimiter Replace(int maxConcurrency) => new(maxConcurrency, _time, RemainingWait, _interval);

    /// <summary>
    /// Waits until this shard may identify. The bucket's next turn is then 5 seconds away, or 5 seconds after the login
    /// is sent if <see cref="RecordSent"/> is told later; a turn still waiting checks again when its wait ends.
    /// </summary>
    public async Task WaitAsync(int shardId, CancellationToken ct)
    {
        int bucket = shardId % _gates.Length;
        await _gates[bucket].WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // A login sent through the previous turn may move the next turn later while this one waits: wait again then
            long target = Interlocked.Read(ref _nextIdentify[bucket]);
            while (true)
            {
                long now = _time.GetTimestamp();
                if (target > now) await Task.Delay(_time.GetElapsedTime(now, target), _time, ct).ConfigureAwait(false);
                long latest = Interlocked.Read(ref _nextIdentify[bucket]);
                if (latest <= target) break;
                target = latest;
            }
            Extend(bucket, _time.GetTimestamp() + ToTimestampTicks(_interval));
        }
        finally
        {
            _gates[bucket].Release();
        }
    }

    /// <summary>
    /// Records that a shard sent its login (IDENTIFY) now: the next turn in its bucket is at least 5 seconds from now,
    /// so a login that left late after its turn (a slow connect) is still spaced from the next one.
    /// </summary>
    public void RecordSent(int shardId) => Extend(shardId % _nextIdentify.Length, _time.GetTimestamp() + ToTimestampTicks(_interval));

    /// <summary>Moves a bucket's next turn to <paramref name="next"/> if that is later; never earlier.</summary>
    private void Extend(int bucket, long next)
    {
        long current = Interlocked.Read(ref _nextIdentify[bucket]);
        while (current < next)
        {
            long seen = Interlocked.CompareExchange(ref _nextIdentify[bucket], next, current);
            if (seen == current) return;
            current = seen;
        }
    }

    private long ToTimestampTicks(TimeSpan span) => (long)(span.TotalSeconds * _time.TimestampFrequency);
}

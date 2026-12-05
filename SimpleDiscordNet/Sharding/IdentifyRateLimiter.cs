namespace SimpleDiscordNet.Sharding;

/// <summary>
/// Paces gateway identifies. Discord allows max_concurrency identifies every 5 seconds, grouped by
/// shard id modulo max_concurrency. This covers the shards in one process, so workers starting at
/// the same moment can still collide. Discord answers that with an invalid session, which is retried.
/// </summary>
internal sealed class IdentifyRateLimiter
{
    private static readonly TimeSpan IdentifyInterval = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time;
    private readonly SemaphoreSlim[] _gates;

    // UTC ticks, so they can be read without a torn value while a bucket is being updated
    private readonly long[] _nextIdentifyTicks;

    /// <param name="maxConcurrency">Discord's max_concurrency for the bot token.</param>
    /// <param name="time">Clock, replaceable in tests.</param>
    /// <param name="notBefore">No identify starts before this time. Used when replacing a limiter, so
    /// identifies already sent through the old one still count.</param>
    public IdentifyRateLimiter(int maxConcurrency, TimeProvider? time = null, DateTimeOffset notBefore = default)
    {
        int buckets = Math.Max(1, maxConcurrency);
        MaxConcurrency = buckets;
        _time = time ?? TimeProvider.System;
        _gates = new SemaphoreSlim[buckets];
        _nextIdentifyTicks = new long[buckets];
        for (int i = 0; i < buckets; i++)
        {
            _gates[i] = new SemaphoreSlim(1, 1);
            _nextIdentifyTicks[i] = notBefore.UtcTicks;
        }
    }

    /// <summary>The number of identify buckets, Discord's max_concurrency.</summary>
    public int MaxConcurrency { get; }

    /// <summary>
    /// The latest time any bucket may next identify. A replacement limiter starts from here.
    /// </summary>
    public DateTimeOffset LatestNextIdentify
    {
        get
        {
            long latest = 0;
            for (int i = 0; i < _nextIdentifyTicks.Length; i++)
            {
                latest = Math.Max(latest, Interlocked.Read(ref _nextIdentifyTicks[i]));
            }
            return new DateTimeOffset(latest, TimeSpan.Zero);
        }
    }

    /// <summary>
    /// Waits until this shard may identify.
    /// </summary>
    public async Task WaitAsync(int shardId, CancellationToken ct)
    {
        int bucket = shardId % _gates.Length;
        await _gates[bucket].WaitAsync(ct).ConfigureAwait(false);
        try
        {
            DateTimeOffset next = new(Interlocked.Read(ref _nextIdentifyTicks[bucket]), TimeSpan.Zero);
            TimeSpan wait = next - _time.GetUtcNow();
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, _time, ct).ConfigureAwait(false);
            }
            Interlocked.Exchange(ref _nextIdentifyTicks[bucket], (_time.GetUtcNow() + IdentifyInterval).UtcTicks);
        }
        finally
        {
            _gates[bucket].Release();
        }
    }
}

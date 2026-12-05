namespace SimpleDiscordNet.Rest;

/// <summary>
/// Hears about REST calls as they end, for statistics. Called on the calling thread, so it must be quick.
/// </summary>
internal interface IRestObserver
{
    /// <summary>A call ended. Status 0 means no answer came. The time runs from startedAt (a Stopwatch timestamp), including rate-limit waits and retries.</summary>
    void Completed(string route, int status, long startedAt);

    /// <summary>
    /// Discord answered a call with 429, too many requests. The call is retried after this.
    /// Shared means Discord's X-RateLimit-Scope was "shared": a limit on the resource, which Discord doesn't count against the bot.
    /// </summary>
    void RateLimited(string route, bool shared);
}

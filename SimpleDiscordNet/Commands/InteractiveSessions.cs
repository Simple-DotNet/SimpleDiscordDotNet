using System.Collections.Concurrent;
using System.Threading.Channels;

namespace SimpleDiscordNet.Commands;

/// <summary>
/// Routes button clicks to code waiting in ConfirmAsync, ChooseAsync or PaginateAsync.
/// Each session has a unique ID inside its buttons' custom_ids, and belongs to the bot that opened it (its REST
/// client), so a bot only claims the buttons of its own sessions.
/// </summary>
internal static class InteractiveSessions
{
    private const string Prefix = "sdn~";
    private const char Separator = '~';

    private sealed record Session(object Owner, Channel<InteractionContext> Clicks);

    private static readonly ConcurrentDictionary<string, Session> Sessions = new();

    /// <param name="owner">The bot's REST client: only that bot's interactions reach the session.</param>
    public static string Open(object owner, out ChannelReader<InteractionContext> clicks)
    {
        ArgumentNullException.ThrowIfNull(owner);
        string id = Guid.NewGuid().ToString("N");
        Channel<InteractionContext> channel = Channel.CreateUnbounded<InteractionContext>();
        Sessions[id] = new Session(owner, channel);
        clicks = channel.Reader;
        return id;
    }

    /// <summary>The private reply to a click on a session that has ended.</summary>
    public const string ExpiredMessage = "⌛ This has expired.";

    /// <summary>
    /// Ends a session and returns the clicks that reached it but weren't read, so the caller can answer them (Discord
    /// shows "This interaction failed" for a click nobody answers). A click that arrives after this isn't delivered:
    /// its sender answers it as expired.
    /// </summary>
    public static IReadOnlyList<InteractionContext> Close(string session)
    {
        if (!Sessions.TryRemove(session, out Session? closed)) return [];

        // Completed first, so no click can be written after the queue is emptied
        closed.Clicks.Writer.TryComplete();
        List<InteractionContext> unread = [];
        while (closed.Clicks.Reader.TryRead(out InteractionContext? click)) unread.Add(click);
        return unread;
    }

    public static string ButtonId(string session, string action) => $"{Prefix}{session}{Separator}{action}";

    /// <summary>True if the custom ID has the shape of a session button, whoever opened the session.</summary>
    public static bool IsSessionButton(string customId) => customId.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>True if the custom ID is a button of a session that <paramref name="owner"/> has open now.</summary>
    public static bool IsOpenFor(object owner, string customId)
        => Find(customId) is { } session && ReferenceEquals(session.Owner, owner);

    public static string ActionOf(string customId) => customId[(customId.LastIndexOf(Separator) + 1)..];

    /// <summary>
    /// Hands a click to the waiting session, if <paramref name="owner"/> opened it.
    /// </summary>
    /// <returns>False if the session has ended or another bot opened it.</returns>
    public static bool TryDeliver(object owner, string customId, InteractionContext click)
        => Find(customId) is { } session && ReferenceEquals(session.Owner, owner) && session.Clicks.Writer.TryWrite(click);

    private static Session? Find(string customId)
    {
        if (!IsSessionButton(customId)) return null;
        int start = Prefix.Length;
        int end = customId.IndexOf(Separator, start);
        if (end < 0) return null;

        return Sessions.TryGetValue(customId[start..end], out Session? session) ? session : null;
    }
}

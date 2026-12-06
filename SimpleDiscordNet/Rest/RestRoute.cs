using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace SimpleDiscordNet.Rest;

/// <summary>
/// The parts of a route the rate limits use, worked out in one pass over the route.
/// </summary>
/// <param name="Template">The route shared by every resource of the same kind (see <see cref="RestRoute.GetTemplate"/>).</param>
/// <param name="Major">The top-level resource a limit is scoped to (see <see cref="RestRoute.GetMajorParameter"/>).</param>
/// <param name="GlobalExempt">True when the route isn't bound to the global limit (see <see cref="RestRoute.IsGlobalLimitExempt"/>).</param>
internal readonly record struct RouteParts(string Template, string Major, bool GlobalExempt);

/// <summary>
/// Breaks a REST route into the parts Discord's rate limits are based on.
/// Discord tracks a limit per bucket hash and top-level resource, so one exhausted channel
/// must not hold back another channel that shares the same hash.
/// </summary>
internal static class RestRoute
{
    private const string Redacted = "***";

    /// <summary>The ID a webhook gives an interaction's first reply, which the library uses in place of a message ID.</summary>
    internal const string OriginalMessage = "@original";

    /// <summary>
    /// Checks an ID that goes into a route or a query and returns it: a Discord ID is a whole number of digits only,
    /// and not 0. Anything else (a path such as "../1", a query, a space, a sign, an empty string) throws
    /// ArgumentException naming the parameter, so an ID typed by a user can't reach another route.
    /// Example: string route = $"/channels/{RestRoute.CheckId(channelId)}/messages";
    /// </summary>
    public static string CheckId(string? id, [CallerArgumentExpression(nameof(id))] string? name = null)
    {
        ArgumentNullException.ThrowIfNull(id, name);
        if (!IsId(id))
            throw new ArgumentException("This isn't a Discord ID: an ID is a whole number made of digits only, such as 123456789012345678.", name);
        return id;
    }

    /// <summary>
    /// Checks a paging cursor (the "before" or "after" of a list call) and returns it: digits only, and 0 is allowed,
    /// because Discord documents 0 as the default of "after" in List Guild Members. Anything else throws
    /// ArgumentException naming the parameter, as <see cref="CheckId"/> does.
    /// Example: string query = $"&after={RestRoute.CheckCursor(after)}";
    /// </summary>
    public static string CheckCursor(string? cursor, [CallerArgumentExpression(nameof(cursor))] string? name = null)
    {
        ArgumentNullException.ThrowIfNull(cursor, name);
        if (!ulong.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            throw new ArgumentException("This isn't a Discord ID: a cursor is a whole number made of digits only, such as 123456789012345678 (or 0).", name);
        return cursor;
    }

    /// <summary>
    /// Checks an emoji that is already escaped for a route (a reaction's emoji) and returns it: it isn't empty, and isn't
    /// "." or ".." (also not written as "%2e"), which the address the call is sent to would remove from the route.
    /// Throws ArgumentException naming the parameter otherwise.
    /// Example: string route = $"/channels/1/messages/2/reactions/{RestRoute.CheckEmoji(Uri.EscapeDataString(emoji))}/@me";
    /// </summary>
    public static string CheckEmoji(string? emoji, [CallerArgumentExpression(nameof(emoji))] string? name = null)
    {
        ArgumentNullException.ThrowIfNull(emoji, name);
        if (emoji.Length == 0 || RestClient.HasDotSegment(emoji))
            throw new ArgumentException("This isn't an emoji: it is empty, \".\" or \"..\". Give a Unicode emoji, or a custom one as \"name:id\".", name);
        return emoji;
    }

    /// <summary>
    /// Like <see cref="CheckId"/>, and also takes "@original", the ID of an interaction's first reply in the
    /// webhook message routes.
    /// </summary>
    public static string CheckMessageId(string? id, [CallerArgumentExpression(nameof(id))] string? name = null)
        => id == OriginalMessage ? id : CheckId(id, name);

    /// <summary>
    /// Returns the token, an interaction's or a webhook's, after checking it can only be one segment of a route: it
    /// isn't empty, "." or "..", and has no '/', '\', '?', '#', '%', space or control character. Throws
    /// ArgumentException naming the parameter otherwise. The token itself isn't checked further; Discord does that.
    /// Example: string route = $"/webhooks/{RestRoute.CheckId(applicationId)}/{RestRoute.CheckToken(token)}";
    /// </summary>
    public static string CheckToken(string? token, [CallerArgumentExpression(nameof(token))] string? name = null)
    {
        ArgumentNullException.ThrowIfNull(token, name);
        if (token.Length == 0 || token is "." or ".." || HasRefusedTokenCharacter(token))
            throw new ArgumentException(@"This isn't an interaction or webhook token: a token is one route segment, with no '/', '\', '?', '#', '%', spaces or control characters.", name);
        return token;
    }

    /// <summary>True when the token has a character that would end or change its route segment.</summary>
    private static bool HasRefusedTokenCharacter(string token)
    {
        foreach (char c in token)
        {
            if (c <= ' ' || c == (char)0x7F || c is '/' or '\\' or '?' or '#' or '%') return true;
        }
        return false;
    }

    /// <summary>True for a Discord ID: digits only, no sign or spaces, and not 0.</summary>
    public static bool IsId(string? id)
        => ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out ulong value) && value != 0;

    private static bool IsTopLevelResource(string segment) => segment is "channels" or "guilds" or "webhooks";

    private static bool HasTokenSegment(string[] segments)
        => segments.Length > 3 && segments[1] is "interactions" or "webhooks";

    private static bool IsDigits(string segment)
    {
        if (segment.Length == 0) return false;
        foreach (char c in segment)
        {
            if (!char.IsAsciiDigit(c)) return false;
        }
        return true;
    }

    private static string[] Split(string route)
    {
        int query = route.IndexOf('?');
        return (query >= 0 ? route[..query] : route).Split('/');
    }

    /// <summary>
    /// The template, top-level resource and global exemption of a route, splitting it once.
    /// Example: RouteParts parts = RestRoute.Parse("/channels/1/messages"); // ("/channels/:major/messages", "1", false)
    /// </summary>
    public static RouteParts Parse(string route)
    {
        string[] segments = Split(route);
        return new RouteParts(Template(route, segments), Major(segments), GlobalExempt(segments));
    }

    /// <summary>
    /// Returns the route shared by every resource of the same kind, such as /channels/:major/messages.
    /// Contains no IDs or tokens, so it is safe to log and to use as a dictionary key.
    /// </summary>
    public static string GetTemplate(string route) => Template(route, Split(route));

    private static string Template(string route, string[] segments)
    {
        bool hasToken = HasTokenSegment(segments);
        StringBuilder template = new(route.Length);

        for (int i = 1; i < segments.Length; i++)
        {
            string segment = segments[i];
            template.Append('/');

            if (i == 2 && IsTopLevelResource(segments[1])) template.Append(":major");
            else if (i == 3 && hasToken) template.Append(":token");
            else if (segments[i - 1] == "reactions") template.Append(":emoji");
            else if (IsDigits(segment)) template.Append(":id");
            else template.Append(segment);
        }

        return template.ToString();
    }

    /// <summary>
    /// Returns the top-level resource a limit is scoped to: a channel, guild, or webhook.
    /// A webhook's token is hashed so it can't reach logs or rate limit events.
    /// </summary>
    public static string GetMajorParameter(string route) => Major(Split(route));

    private static string Major(string[] segments)
    {
        if (segments.Length < 3) return string.Empty;

        if (HasTokenSegment(segments))
        {
            return $"{segments[2]}/{segments[3].GetHashCode():x}";
        }

        return IsTopLevelResource(segments[1]) ? segments[2] : string.Empty;
    }

    /// <summary>
    /// Interaction endpoints, including followups sent with an interaction token, aren't bound to the global limit.
    /// Reads the route in place, without splitting it.
    /// </summary>
    public static bool IsGlobalLimitExempt(string route)
    {
        int query = route.IndexOf('?');
        ReadOnlySpan<char> first = FirstSegment(query >= 0 ? route.AsSpan(0, query) : route, out int segments);
        return segments > 1 && (first.SequenceEqual("interactions") || (segments > 3 && first.SequenceEqual("webhooks")));
    }

    /// <summary>
    /// True for an interaction route: an /interactions route, or a webhook route with a token whose webhook is the bot's
    /// application (an interaction's follow-up, sent to /webhooks/{application ID}/{interaction token}). Another
    /// webhook's route with a token is an ordinary call. While the application ID isn't known (0), every webhook route
    /// with a token counts, so no interaction reply is held back.
    /// </summary>
    public static bool IsInteractionRoute(string route, ulong applicationId)
    {
        if (!IsGlobalLimitExempt(route)) return false;
        const string prefix = "/webhooks/";
        if (!route.StartsWith(prefix, StringComparison.Ordinal)) return true; // /interactions/...
        if (applicationId == 0) return true;
        int end = route.IndexOf('/', prefix.Length);
        ReadOnlySpan<char> id = end < 0 ? route.AsSpan(prefix.Length) : route.AsSpan(prefix.Length, end - prefix.Length);
        return ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out ulong webhookId) && webhookId == applicationId;
    }

    private static bool GlobalExempt(string[] segments)
        => segments.Length > 1 && (segments[1] == "interactions" || HasTokenSegment(segments));

    /// <summary>
    /// Removes interaction and webhook tokens from a route so it can be logged. A route without one is returned as it is.
    /// Empty segments (a route with "//") are skipped, so the token is found there too. A slash written as %2F is read as
    /// a slash for this, so a token joined to the ID with one is found as well; the route that comes back then shows it
    /// as a plain slash.
    /// </summary>
    public static string Redact(string route)
    {
        string redacted = RedactSegments(route);
        if (route.Contains("%2", StringComparison.OrdinalIgnoreCase))
        {
            string plain = route.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);
            string redactedPlain = RedactSegments(plain);
            // Only when reading the encoded slashes found a token: other routes are logged as they are
            if (!string.Equals(redactedPlain, plain, StringComparison.Ordinal)) return redactedPlain;
        }
        return redacted;
    }

    private static string RedactSegments(string route)
    {
        if (route.Contains("//", StringComparison.Ordinal)) return RedactSkippingEmpty(route);

        // The same test as HasTokenSegment, made in place so the usual route, which has no token, isn't split
        ReadOnlySpan<char> first = FirstSegment(route, out int count);
        if (count <= 3 || !(first.SequenceEqual("interactions") || first.SequenceEqual("webhooks"))) return route;

        string[] segments = route.Split('/');
        segments[3] = Redacted;
        return string.Join('/', segments);
    }

    /// <summary>
    /// Redact for a route with empty segments: the first non-empty segment says whether it has a token, and the
    /// token is the second non-empty segment after it (after the ID).
    /// </summary>
    private static string RedactSkippingEmpty(string route)
    {
        string[] segments = route.Split('/');
        int seen = 0;
        bool hasToken = false;
        for (int i = 0; i < segments.Length; i++)
        {
            if (segments[i].Length == 0) continue;
            if (seen == 0)
            {
                hasToken = segments[i] is "interactions" or "webhooks";
                if (!hasToken) return route;
            }
            else if (seen == 2)
            {
                segments[i] = Redacted;
                return string.Join('/', segments);
            }
            seen++;
        }
        return route;
    }

    /// <summary>The path's second '/'-separated part (the first after the leading slash), and how many parts it has.</summary>
    private static ReadOnlySpan<char> FirstSegment(ReadOnlySpan<char> path, out int segments)
    {
        segments = path.Count('/') + 1;

        int slash = path.IndexOf('/');
        if (slash < 0) return [];
        ReadOnlySpan<char> rest = path[(slash + 1)..];
        int end = rest.IndexOf('/');
        return end < 0 ? rest : rest[..end];
    }
}

using System.Buffers;
using System.Text.RegularExpressions;

namespace SimpleDiscordNet.Logging;

/// <summary>Makes text from outside (such as Discord's error replies) safe to put in a log.</summary>
internal static partial class LogText
{
    /// <summary>The most characters of a reply body that are logged.</summary>
    public const int MaxBodyLength = 1000;

    /// <summary>
    /// How far past <see cref="MaxBodyLength"/> the text is scrubbed before it is cut (more if a run of token characters
    /// crosses that point), so a token that crosses the cut is hidden whole, and the text still fills the cap after
    /// tokens shrink to ***.
    /// </summary>
    internal const int ScrubMargin = 512;

    /// <summary>
    /// Hides anything shaped like a bot, webhook or interaction token, then caps a reply body at
    /// <see cref="MaxBodyLength"/> characters, and turns line breaks and other control characters into spaces so one
    /// reply is one log line: C0 and C1 controls (U+0000 to U+001F, DEL and U+0080 to U+009F, which hold NEL U+0085),
    /// the line and paragraph separators U+2028 and U+2029, and the format characters that can reorder or reshape how a
    /// log line reads: the bidirectional controls (U+061C, U+200E, U+200F, U+202A to U+202E, U+2066 to U+2069) and the
    /// deprecated formatting controls (U+206A to U+206F). The invisible characters that only join or separate
    /// (U+200B zero width space, U+200C and U+200D zero width non-joiner and joiner, U+2060 word joiner, U+FEFF) are kept:
    /// they can't reorder text or break a line, and the joiners are part of how emoji and several scripts are written, so
    /// removing them would damage a legitimate name. Tokens are hidden before the cut, so no piece of one is left at the
    /// edge, and the cut never splits a surrogate pair.
    /// </summary>
    public static string Body(string? body)
    {
        if (string.IsNullOrEmpty(body)) return string.Empty;
        // Only the part that can be shown is scrubbed, plus the margin, so a huge reply costs little. The part never
        // ends inside a run of token characters, so a token is never scrubbed in pieces too short to match
        int end = Math.Min(body.Length, MaxBodyLength + ScrubMargin);
        while (end < body.Length && IsTokenChar(body[end]) && IsTokenChar(body[end - 1])) end++;
        if (end < body.Length && char.IsHighSurrogate(body[end - 1])) end++;
        string window = end < body.Length ? body[..end] : body;
        string text = TokenShape().Replace(window, "***");
        bool cut = text.Length > MaxBodyLength || window.Length < body.Length;
        if (text.Length > MaxBodyLength)
        {
            // A cut between the two halves of a surrogate pair would leave half a character
            int length = char.IsHighSurrogate(text[MaxBodyLength - 1]) ? MaxBodyLength - 1 : MaxBodyLength;
            text = text[..length];
        }
        if (text.AsSpan().ContainsAny(LineBreaking))
        {
            text = string.Create(text.Length, text, static (span, source) =>
            {
                for (int i = 0; i < span.Length; i++) span[i] = LineBreaking.Contains(source[i]) ? ' ' : source[i];
            });
        }
        return cut ? text + $"... (more characters; {body.Length} in all)" : text;
    }

    // The characters Body turns into spaces: what can break a log line, or change how it reads
    private static readonly SearchValues<char> LineBreaking = SearchValues.Create(LineBreakingChars());

    private static char[] LineBreakingChars()
    {
        List<char> chars = [];
        for (int c = 0x00; c <= 0x1F; c++) chars.Add((char)c); // C0 controls: tab, line feed, carriage return and the rest
        for (int c = 0x7F; c <= 0x9F; c++) chars.Add((char)c); // DEL and the C1 controls, NEL (0x85) among them
        chars.Add((char)0x2028); // line separator
        chars.Add((char)0x2029); // paragraph separator
        chars.Add((char)0x061C); // Arabic letter mark
        chars.Add((char)0x200E); // left-to-right mark
        chars.Add((char)0x200F); // right-to-left mark
        for (int c = 0x202A; c <= 0x202E; c++) chars.Add((char)c); // bidirectional embeddings and overrides
        for (int c = 0x2066; c <= 0x2069; c++) chars.Add((char)c); // bidirectional isolates
        for (int c = 0x206A; c <= 0x206F; c++) chars.Add((char)c); // deprecated formatting controls (swapping, shaping, digits)
        return [.. chars];
    }

    private static bool IsTokenChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.';

    // A bot token is three dot-separated base64url parts; webhook and interaction tokens are one long run.
    [GeneratedRegex(@"[A-Za-z0-9_\-]{20,}\.[A-Za-z0-9_\-]{4,}\.[A-Za-z0-9_\-]{20,}|[A-Za-z0-9_\-]{60,}", RegexOptions.CultureInvariant)]
    private static partial Regex TokenShape();
}

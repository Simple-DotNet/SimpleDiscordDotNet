using System.Text.RegularExpressions;

namespace SimpleDiscordNet.Logging;

/// <summary>Makes text from outside (such as Discord's error replies) safe to put in a log.</summary>
internal static partial class LogText
{
    /// <summary>The most characters of a reply body that are logged.</summary>
    public const int MaxBodyLength = 1000;

    /// <summary>
    /// Caps a reply body at <see cref="MaxBodyLength"/> characters, hides anything shaped like a bot, webhook or
    /// interaction token, and turns line breaks and other control characters into spaces so one reply is one log line.
    /// </summary>
    public static string Body(string? body)
    {
        if (string.IsNullOrEmpty(body)) return string.Empty;
        bool cut = body.Length > MaxBodyLength;
        string text = cut ? body[..MaxBodyLength] : body;
        text = TokenShape().Replace(text, "***");
        if (text.AsSpan().ContainsAnyInRange('\0', '\u001f'))
        {
            text = string.Create(text.Length, text, static (span, source) =>
            {
                for (int i = 0; i < span.Length; i++) span[i] = char.IsControl(source[i]) ? ' ' : source[i];
            });
        }
        return cut ? text + $"... ({body.Length - MaxBodyLength} more characters)" : text;
    }

    // A bot token is three dot-separated base64url parts; webhook and interaction tokens are one long run.
    [GeneratedRegex(@"[A-Za-z0-9_\-]{20,}\.[A-Za-z0-9_\-]{4,}\.[A-Za-z0-9_\-]{20,}|[A-Za-z0-9_\-]{60,}", RegexOptions.CultureInvariant)]
    private static partial Regex TokenShape();
}

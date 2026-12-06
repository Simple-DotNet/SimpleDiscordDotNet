using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// Checks the IDs and addresses nodes send each other, before they are kept or logged. A value with a line break,
/// another control character, a space or an invisible formatting character (such as a right-to-left override or a
/// tag character above U+FFFF) is refused, as is an unpaired surrogate, so one node can't write fake lines into another's log.
/// </summary>
internal static class ClusterId
{
    /// <summary>The longest member ID accepted.</summary>
    public const int MaxIdLength = 128;

    /// <summary>The longest member address accepted.</summary>
    public const int MaxUrlLength = 512;

    /// <summary>
    /// True for a member ID: 1 to <see cref="MaxIdLength"/> characters, none of them a control character, a space or
    /// an invisible formatting character.
    /// </summary>
    public static bool IsValidId([NotNullWhen(true)] string? id) => id is { Length: > 0 and <= MaxIdLength } && IsPlain(id);

    /// <summary>
    /// True for a member address: an absolute http or https URL of at most <see cref="MaxUrlLength"/> characters,
    /// without a user name or password, and with no character <see cref="IsValidId"/> refuses.
    /// </summary>
    public static bool IsValidUrl([NotNullWhen(true)] string? url)
        => url is { Length: > 0 and <= MaxUrlLength } && IsPlain(url)
           && Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
           && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
           && uri.UserInfo.Length == 0;

    /// <summary>
    /// True for a sender instance: 16 to 64 hex digits, as <see cref="NewInstance"/> makes.
    /// </summary>
    public static bool IsValidInstance([NotNullWhen(true)] string? instance)
        => instance is { Length: >= 16 and <= 64 } && instance.All(char.IsAsciiHexDigit);

    /// <summary>A new random sender instance, made once per worker or coordinator object.</summary>
    public static string NewInstance() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

    /// <summary>
    /// The worker ID used when none is given: this machine's name and the port of the listen address, such as
    /// "BUILD01-8080". It is the same for every start of a worker on the same machine and port, so a worker restarted after
    /// a crash comes back as the same member and the coordinator keeps its shards held for the process it replaces. (A random
    /// ID would make every restart a new member, and the crashed one's entry would stay on the member list.) Two workers on
    /// one machine need different ports anyway. A listen address that names no port (port 0, or none readable) can't give a
    /// stable ID, so a new random part is used. Machines that share a name and listen on the same port need IDs set by hand.
    /// Example: ClusterId.DefaultWorkerId("http://+:8080/") is "BUILD01-8080" on a machine named BUILD01.
    /// </summary>
    public static string DefaultWorkerId(string listenUrl) => DefaultWorkerId(listenUrl, Environment.MachineName);

    internal static string DefaultWorkerId(string listenUrl, string machineName)
    {
        // Leaves room for "-" and a 5-digit port (or the 32-digit random part)
        const int maxName = MaxIdLength - 1 - 32;
        StringBuilder name = new();
        string source = machineName ?? string.Empty;
        for (int i = 0; i < source.Length;)
        {
            // A character above U+FFFF is one rune of two chars; an unpaired surrogate is no rune at all
            bool valid = Rune.DecodeFromUtf16(source.AsSpan(i), out Rune rune, out int consumed) == System.Buffers.OperationStatus.Done;
            consumed = Math.Max(1, consumed);
            if (name.Length + (valid ? rune.Utf16SequenceLength : 1) > maxName) break;
            if (!valid || IsInvisible(rune) || Rune.IsWhiteSpace(rune)) name.Append('-');
            else name.Append(source, i, consumed);
            i += consumed;
        }
        if (name.Length == 0) name.Append("worker");

        return ShardUrl.PortOf(listenUrl) is { } port
            ? string.Create(CultureInfo.InvariantCulture, $"{name}-{port}")
            : $"{name}-{Guid.NewGuid():N}";
    }

    /// <summary>
    /// True for a control character or a formatting character (category Format: a right-to-left override, a zero-width
    /// space, the tag characters U+E0000 to U+E007F and the like), tested on the whole character, so one above
    /// U+FFFF (two UTF-16 chars) is judged as a whole and not as two surrogates.
    /// </summary>
    internal static bool IsInvisible(Rune rune) => Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format;

    /// <summary>
    /// True when the text has no control character, white space or formatting character, judged per character (rune), and
    /// no unpaired surrogate (which isn't text and would be written as a replacement character).
    /// </summary>
    internal static bool IsPlain(string text)
    {
        for (int i = 0; i < text.Length;)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(i), out Rune rune, out int consumed) != System.Buffers.OperationStatus.Done) return false;
            if (IsInvisible(rune) || Rune.IsWhiteSpace(rune)) return false;
            i += consumed;
        }
        return true;
    }
}

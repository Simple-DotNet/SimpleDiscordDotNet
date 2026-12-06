using System.Globalization;
using System.Text;

namespace SimpleDiscordNet.Web;

/// <summary>
/// The request line and headers of one HTTP/1.1 request, read strictly. Anything a lenient server might read one way
/// and a proxy in front of it another way is refused: folded header lines, bare CR or LF, spaces before a colon,
/// Content-Length together with Transfer-Encoding, differing Content-Lengths, a missing or repeated Host, dot segments,
/// backslashes and encoded slashes in the path. Header values are read as Latin-1, as HTTP defines.
/// </summary>
internal sealed class HttpRequestHead
{
    private static readonly string[] SingleHeaders =
        ["host", "content-length", "transfer-encoding", "authorization", "content-type", "upgrade", "expect",
         "sec-websocket-key", "sec-websocket-version"];

    private readonly List<KeyValuePair<string, string>> _headers;

    private HttpRequestHead(string method, string target, string path, string query, bool http11, List<KeyValuePair<string, string>> headers)
    {
        Method = method;
        Target = target;
        Path = path;
        Query = query;
        IsHttp11 = http11;
        _headers = headers;
    }

    /// <summary>GET, POST and the rest, as sent (methods are case-sensitive).</summary>
    public string Method { get; }

    /// <summary>The path and query exactly as sent, for example /api/v10/channels/1/messages?limit=5.</summary>
    public string Target { get; }

    /// <summary>The path as sent, still percent-encoded.</summary>
    public string Path { get; }

    /// <summary>The query with its leading '?', or empty.</summary>
    public string Query { get; }

    public bool IsHttp11 { get; }

    /// <summary>The body's length from Content-Length; null when there is none or the body is chunked.</summary>
    public long? ContentLength { get; private set; }

    public bool Chunked { get; private set; }

    public bool HasBody => Chunked || ContentLength > 0;

    /// <summary>True when the client asked to close the connection after this request.</summary>
    public bool Close { get; private set; }

    public bool ExpectsContinue { get; private set; }

    public IReadOnlyList<KeyValuePair<string, string>> Headers => _headers;

    /// <summary>The value of a header, or null. Names ignore case.</summary>
    public string? this[string name]
    {
        get
        {
            foreach (KeyValuePair<string, string> header in _headers)
            {
                if (string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase)) return header.Value;
            }
            return null;
        }
    }

    /// <summary>True if a comma-separated header (such as Connection) holds this token. Ignores case.</summary>
    public bool HasToken(string name, string token)
    {
        foreach (KeyValuePair<string, string> header in _headers)
        {
            if (!string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (string part in header.Value.Split(','))
            {
                if (string.Equals(part.Trim(), token, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Reads a request head: everything before the empty line, without that line's CRLF CRLF.
    /// On failure gives the status to answer with (400, 414, 431, 501 or 505) and a reason for the log.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> head, int maxHeaderCount, out HttpRequestHead? request, out int status, out string? error)
    {
        request = null;
        status = 400;
        error = null;

        int lineEnd = head.IndexOf("\r\n"u8);
        ReadOnlySpan<byte> requestLine = lineEnd < 0 ? head : head[..lineEnd];
        ReadOnlySpan<byte> rest = lineEnd < 0 ? [] : head[(lineEnd + 2)..];
        if (!CheckLineEndings(head, out error)) return false;

        // Request line: method SP target SP version, single spaces only
        int firstSpace = requestLine.IndexOf((byte)' ');
        if (firstSpace <= 0) return Fail("No method", out error);
        ReadOnlySpan<byte> method = requestLine[..firstSpace];
        if (!IsToken(method)) return Fail("Bad method", out error);
        ReadOnlySpan<byte> afterMethod = requestLine[(firstSpace + 1)..];
        int secondSpace = afterMethod.IndexOf((byte)' ');
        if (secondSpace <= 0) return Fail("No request target", out error);
        ReadOnlySpan<byte> target = afterMethod[..secondSpace];
        ReadOnlySpan<byte> version = afterMethod[(secondSpace + 1)..];
        bool http11;
        if (version.SequenceEqual("HTTP/1.1"u8)) http11 = true;
        else if (version.SequenceEqual("HTTP/1.0"u8)) http11 = false;
        else
        {
            status = version.StartsWith("HTTP/"u8) ? 505 : 400;
            error = "Unsupported HTTP version";
            return false;
        }
        if (target.Length > 8 * 1024)
        {
            status = 414;
            error = "Request target too long";
            return false;
        }
        if (!CheckTarget(target, out error)) return false;

        string targetText = Encoding.ASCII.GetString(target);
        int queryStart = targetText.IndexOf('?', StringComparison.Ordinal);
        string path = queryStart < 0 ? targetText : targetText[..queryStart];
        string query = queryStart < 0 ? string.Empty : targetText[queryStart..];
        if (!CheckPath(path, out error)) return false;

        // Headers
        List<KeyValuePair<string, string>> headers = [];
        while (!rest.IsEmpty)
        {
            int end = rest.IndexOf("\r\n"u8);
            ReadOnlySpan<byte> line = end < 0 ? rest : rest[..end];
            rest = end < 0 ? [] : rest[(end + 2)..];
            if (line.IsEmpty) return Fail("Empty header line", out error);
            if (line[0] is (byte)' ' or (byte)'\t') return Fail("Folded header line", out error);
            int colon = line.IndexOf((byte)':');
            if (colon <= 0) return Fail("Header without a name", out error);
            ReadOnlySpan<byte> name = line[..colon];
            if (!IsToken(name)) return Fail("Bad header name", out error); // also refuses a space before the colon
            ReadOnlySpan<byte> value = line[(colon + 1)..].Trim(" \t"u8);
            foreach (byte b in value)
            {
                if ((b < 0x20 && b != (byte)'\t') || b == 0x7F) return Fail("Control character in a header", out error);
            }
            if (headers.Count == maxHeaderCount)
            {
                status = 431;
                error = "Too many headers";
                return false;
            }
            headers.Add(new(Encoding.ASCII.GetString(name), Encoding.Latin1.GetString(value)));
        }

        HttpRequestHead parsed = new(Encoding.ASCII.GetString(method), targetText, path, query, http11, headers);
        if (!parsed.CheckHeaders(out status, out error)) return false;
        request = parsed;
        return true;
    }

    private bool CheckHeaders(out int status, out string? error)
    {
        status = 400;
        error = null;
        string? contentLength = null;
        int hosts = 0;
        Dictionary<string, int> counts = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> header in _headers)
        {
            string name = header.Key;
            if (Array.IndexOf(SingleHeaders, name.ToLowerInvariant()) >= 0)
            {
                counts[name] = counts.GetValueOrDefault(name) + 1;
                if (string.Equals(name, "content-length", StringComparison.OrdinalIgnoreCase))
                {
                    if (contentLength is not null && contentLength != header.Value) return Fail("Differing Content-Length headers", out error);
                    contentLength = header.Value;
                }
                else if (counts[name] > 1)
                {
                    return Fail($"Repeated {name} header", out error);
                }
            }
            if (string.Equals(name, "host", StringComparison.OrdinalIgnoreCase)) hosts++;
        }

        if (IsHttp11 && hosts != 1) return Fail("HTTP/1.1 needs one Host header", out error);

        string? transferEncoding = this["Transfer-Encoding"];
        if (transferEncoding is not null)
        {
            if (contentLength is not null) return Fail("Both Content-Length and Transfer-Encoding", out error);
            if (!IsHttp11) return Fail("Transfer-Encoding in HTTP/1.0", out error);
            if (!string.Equals(transferEncoding.Trim(), "chunked", StringComparison.OrdinalIgnoreCase))
            {
                status = 501;
                error = "Only chunked transfer coding is supported";
                return false;
            }
            Chunked = true;
        }

        if (contentLength is not null)
        {
            if (contentLength.Length is 0 or > 18 || !contentLength.All(char.IsAsciiDigit)) return Fail("Bad Content-Length", out error);
            ContentLength = long.Parse(contentLength, NumberStyles.None, CultureInfo.InvariantCulture);
        }

        Close = !IsHttp11 ? !HasToken("Connection", "keep-alive") : HasToken("Connection", "close");

        string? expect = this["Expect"];
        if (expect is not null)
        {
            if (!string.Equals(expect.Trim(), "100-continue", StringComparison.OrdinalIgnoreCase))
            {
                status = 417;
                error = "Unsupported Expect";
                return false;
            }
            ExpectsContinue = IsHttp11;
        }
        return true;
    }

    /// <summary>Every LF must follow a CR and every CR must come before an LF.</summary>
    private static bool CheckLineEndings(ReadOnlySpan<byte> head, out string? error)
    {
        error = null;
        for (int i = 0; i < head.Length; i++)
        {
            if (head[i] == (byte)'\n' && (i == 0 || head[i - 1] != (byte)'\r')) return Fail("Bare LF", out error);
            if (head[i] == (byte)'\r' && (i + 1 >= head.Length || head[i + 1] != (byte)'\n')) return Fail("Bare CR", out error);
        }
        return true;
    }

    /// <summary>Only origin-form targets (starting with /), visible ASCII, no fragment, no backslash, valid escapes.</summary>
    private static bool CheckTarget(ReadOnlySpan<byte> target, out string? error)
    {
        error = null;
        if (target.IsEmpty || target[0] != (byte)'/') return Fail("The request target must start with /", out error);
        for (int i = 0; i < target.Length; i++)
        {
            byte b = target[i];
            if (b <= 0x20 || b >= 0x7F || b is (byte)'#' or (byte)'\\') return Fail("Bad character in the request target", out error);
            if (b == (byte)'%' && (i + 2 >= target.Length || !IsHex(target[i + 1]) || !IsHex(target[i + 2])))
                return Fail("Bad escape in the request target", out error);
        }
        return true;
    }

    /// <summary>No . or .. segments (also encoded) and no encoded slash, backslash or NUL, so every route sees one path.</summary>
    private static bool CheckPath(string path, out string? error)
    {
        error = null;
        if (path.Contains("%2f", StringComparison.OrdinalIgnoreCase) || path.Contains("%5c", StringComparison.OrdinalIgnoreCase)
            || path.Contains("%00", StringComparison.Ordinal))
            return Fail("Encoded slash, backslash or NUL in the path", out error);
        foreach (string segment in path.Split('/'))
        {
            string plain = segment.Replace("%2e", ".", StringComparison.OrdinalIgnoreCase);
            if (plain is "." or "..") return Fail("Dot segment in the path", out error);
        }
        return true;
    }

    private static bool IsHex(byte b) => b is >= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f' or >= (byte)'A' and <= (byte)'F';

    /// <summary>An HTTP token: letters, digits and !#$%&amp;'*+-.^_`|~.</summary>
    internal static bool IsToken(ReadOnlySpan<byte> value)
    {
        if (value.IsEmpty) return false;
        foreach (byte b in value)
        {
            bool ok = b is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9'
                or (byte)'!' or (byte)'#' or (byte)'$' or (byte)'%' or (byte)'&' or (byte)'\'' or (byte)'*' or (byte)'+'
                or (byte)'-' or (byte)'.' or (byte)'^' or (byte)'_' or (byte)'`' or (byte)'|' or (byte)'~';
            if (!ok) return false;
        }
        return true;
    }

    private static bool Fail(string reason, out string? error)
    {
        error = reason;
        return false;
    }

    /// <summary>
    /// Checks a request target as a request line's is checked (length, characters, escapes, dot segments, encoded slashes)
    /// and splits it into the path and the query with its '?'. The host uses it for the calls inside encrypted requests.
    /// </summary>
    internal static bool TrySplitTarget(string target, out string path, out string query)
    {
        path = query = string.Empty;
        if (target.Length > 8 * 1024 || !Ascii.IsValid(target)) return false;
        if (!CheckTarget(Encoding.ASCII.GetBytes(target), out _)) return false;
        int queryStart = target.IndexOf('?', StringComparison.Ordinal);
        path = queryStart < 0 ? target : target[..queryStart];
        query = queryStart < 0 ? string.Empty : target[queryStart..];
        return CheckPath(path, out _);
    }
}

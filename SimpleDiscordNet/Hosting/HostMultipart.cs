using System.Security.Cryptography;
using System.Text;

namespace SimpleDiscordNet.Hosting;

/// <summary>
/// A client's multipart/form-data upload (files plus payload_json), read strictly so the guard can check its JSON, then
/// written again with a new boundary. Discord gets the parts exactly as they were read here, so a body that another
/// parser would read differently can't carry anything past the check.
/// </summary>
internal sealed class HostMultipart
{
    public const string PayloadName = "payload_json";
    private const int MaxParts = 64;
    private const int MaxPartHeaderBytes = 8 * 1024;

    /// <summary>Plain fields Discord reads as text; they can't name another message or server.</summary>
    private static readonly string[] TextFields = ["content", "nonce", "tts", "flags"];

    private readonly List<Part> _parts;

    private HostMultipart(List<Part> parts) => _parts = parts;

    /// <param name="HeaderLines">
    /// The part's header lines as the host writes them from what it read (Latin-1), without their CRLF. When the
    /// payload_json part has a type, it is written as plain application/json.
    /// </param>
    /// <param name="Data">The part's content.</param>
    /// <param name="IsPayload">True for the payload_json part.</param>
    private sealed record Part(List<string> HeaderLines, ReadOnlyMemory<byte> Data, bool IsPayload);

    /// <summary>The payload_json part's content, or null when there is none.</summary>
    public ReadOnlyMemory<byte>? Payload => _parts.Find(static p => p.IsPayload)?.Data;

    /// <summary>True when the type is multipart of any kind (the caller then needs <see cref="TryRead"/> to accept it).</summary>
    public static bool IsMultipart(string? contentType)
        => contentType is not null && contentType.TrimStart().StartsWith("multipart/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads a form. Refuses anything unusual: a type other than multipart/form-data, a bad or repeated boundary, a
    /// preamble, folded or repeated headers, name* parameters, a second payload_json, and fields other than payload_json,
    /// files and a few plain text fields.
    /// </summary>
    public static bool TryRead(ReadOnlyMemory<byte> body, string contentType, out HostMultipart? form, out string? problem)
    {
        form = null;
        if (!TryBoundary(contentType, out string? boundary, out problem)) return false;
        byte[] delimiter = Encoding.ASCII.GetBytes("--" + boundary);
        byte[] nextDelimiter = Encoding.ASCII.GetBytes("\r\n--" + boundary);
        ReadOnlySpan<byte> all = body.Span;
        if (!all.StartsWith(delimiter) || !all[delimiter.Length..].StartsWith("\r\n"u8)) return Fail("The form must start with its boundary.", out problem);

        List<Part> parts = [];
        int at = delimiter.Length + 2;
        while (true)
        {
            if (parts.Count == MaxParts) return Fail("The form has too many parts.", out problem);
            ReadOnlySpan<byte> rest = all[at..];
            int headEnd = rest.StartsWith("\r\n"u8) ? 0 : rest.IndexOf("\r\n\r\n"u8);
            if (headEnd < 0 || headEnd > MaxPartHeaderBytes) return Fail("A form part's headers are missing or too long.", out problem);
            if (!TryHeaders(rest[..headEnd], out List<string>? lines, out string? name, out bool isFile, out problem)) return false;
            int dataStart = at + headEnd + (headEnd == 0 ? 2 : 4);
            int dataLength = all[dataStart..].IndexOf(nextDelimiter);
            if (dataLength < 0) return Fail("The form doesn't end with its boundary.", out problem);

            bool isPayload = name == PayloadName;
            if (isPayload && parts.Exists(static p => p.IsPayload)) return Fail("The form has more than one payload_json.", out problem);
            if (!isPayload && !(isFile ? IsFileName(name!) : Array.IndexOf(TextFields, name) >= 0))
                return Fail($"The host passes on only payload_json and files[n] in a form, not '{name}'.", out problem);
            // The JSON was checked as UTF-8 and is written again as UTF-8: a type the client gave becomes plain
            // application/json, so no charset it gave can make Discord read the JSON as anything else
            if (isPayload && lines!.Count > 1) lines = [lines[0], "Content-Type: application/json"];
            parts.Add(new Part(lines!, body.Slice(dataStart, dataLength), isPayload));

            at = dataStart + dataLength + nextDelimiter.Length;
            ReadOnlySpan<byte> after = all[at..];
            if (after.StartsWith("--"u8)) break; // the closing boundary; anything after it is dropped
            if (!after.StartsWith("\r\n"u8)) return Fail("A form boundary is followed by something else.", out problem);
            at += 2;
        }

        form = new HostMultipart(parts);
        return true;
    }

    /// <summary>
    /// The form written again with a new boundary, with <paramref name="payload"/> as payload_json if given. It is written
    /// into one array of exactly its size (worked out first from the parts), so the rewrite holds one copy of the body and
    /// no more: that is the copy the server's body room counts for it (the guard's copy, see ServerHosting).
    /// </summary>
    public (byte[] Body, string ContentType) Write(ReadOnlyMemory<byte>? payload)
    {
        while (true)
        {
            string boundary = "host-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            byte[] marker = Encoding.ASCII.GetBytes(boundary);
            if (_parts.Exists(p => (p.IsPayload && payload is { } replaced ? replaced : p.Data).Span.IndexOf(marker) >= 0)) continue; // practically never

            byte[] opening = Encoding.ASCII.GetBytes("--" + boundary + "\r\n");
            byte[] closing = Encoding.ASCII.GetBytes("--" + boundary + "--\r\n");
            byte[][] heads = new byte[_parts.Count][];
            int total = closing.Length;
            for (int i = 0; i < _parts.Count; i++)
            {
                Part part = _parts[i];
                heads[i] = Encoding.Latin1.GetBytes(string.Concat(part.HeaderLines.Select(static line => line + "\r\n")) + "\r\n");
                total = checked(total + opening.Length + heads[i].Length + Content(part, payload).Length + 2);
            }

            byte[] output = new byte[total];
            int at = 0;
            for (int i = 0; i < _parts.Count; i++)
            {
                opening.CopyTo(output, at);
                at += opening.Length;
                heads[i].CopyTo(output, at);
                at += heads[i].Length;
                ReadOnlyMemory<byte> data = Content(_parts[i], payload);
                data.CopyTo(output.AsMemory(at));
                at += data.Length;
                output[at++] = (byte)'\r';
                output[at++] = (byte)'\n';
            }
            closing.CopyTo(output, at);
            return (output, "multipart/form-data; boundary=" + boundary);
        }
    }

    private static ReadOnlyMemory<byte> Content(Part part, ReadOnlyMemory<byte>? payload) => part.IsPayload && payload is { } json ? json : part.Data;

    /// <summary>The boundary of a multipart/form-data type: 1 to 70 of RFC 2046's characters, without spaces.</summary>
    private static bool TryBoundary(string contentType, out string? boundary, out string? problem)
    {
        boundary = null;
        string[] pieces = contentType.Split(';');
        if (!string.Equals(pieces[0].Trim(), "multipart/form-data", StringComparison.OrdinalIgnoreCase))
            return Fail("Only multipart/form-data uploads are passed on.", out problem);
        for (int i = 1; i < pieces.Length; i++)
        {
            string piece = pieces[i].Trim();
            int equals = piece.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0) return Fail("The upload's type can't be read.", out problem);
            if (!string.Equals(piece[..equals].Trim(), "boundary", StringComparison.OrdinalIgnoreCase)) continue;
            if (boundary is not null) return Fail("The upload's type has more than one boundary.", out problem);
            string value = piece[(equals + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') value = value[1..^1];
            boundary = value;
        }
        if (boundary is null || boundary.Length is 0 or > 70 || !boundary.All(IsBoundaryChar))
            return Fail("The upload's boundary is missing or not allowed.", out problem);
        problem = null;
        return true;
    }

    private static bool IsBoundaryChar(char c) => char.IsAsciiLetterOrDigit(c) || "'()+_,-./:=?".Contains(c, StringComparison.Ordinal);

    /// <summary>
    /// A part's headers: exactly one Content-Disposition of form-data with a name, and an optional Content-Type. They are
    /// written again from what was read here (the name, the file name and the type), so Discord can't read a parameter
    /// this check didn't; other headers (such as Content-Length, which some libraries add) are dropped.
    /// </summary>
    private static bool TryHeaders(ReadOnlySpan<byte> block, out List<string>? lines, out string? name, out bool isFile, out string? problem)
    {
        lines = [];
        name = null;
        isFile = false;
        string? disposition = null;
        string? type = null;
        foreach (string line in Encoding.Latin1.GetString(block).Split("\r\n"))
        {
            if (line.Length == 0 || line[0] is ' ' or '\t' || line.Contains('\r') || line.Contains('\n'))
                return Fail("A form part has a broken header line.", out problem);
            int colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0 || !Web.HttpRequestHead.IsToken(Encoding.Latin1.GetBytes(line[..colon]))) return Fail("A form part has a broken header line.", out problem);
            string header = line[..colon];
            string value = line[(colon + 1)..].Trim();
            if (value.Any(static c => (c < 0x20 && c != '\t') || c == 0x7F)) return Fail("A form part has a broken header line.", out problem);
            if (string.Equals(header, "Content-Disposition", StringComparison.OrdinalIgnoreCase))
            {
                if (name is not null) return Fail("A form part has more than one Content-Disposition.", out problem);
                if (!TryDisposition(value, out name, out isFile, out disposition)) return Fail("A form part's Content-Disposition can't be read.", out problem);
            }
            else if (string.Equals(header, "Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                if (type is not null) return Fail("A form part has more than one Content-Type.", out problem);
                // A media type and its parameters: visible ASCII and spaces only, no quotes
                if (value.Length == 0 || value.Any(static c => c is < ' ' or > '~' or '"' or '\\')) return Fail("A form part's Content-Type can't be read.", out problem);
                type = value;
            }
        }
        if (name is null) return Fail("A form part has no Content-Disposition.", out problem);
        lines.Add("Content-Disposition: " + disposition);
        if (type is not null) lines.Add("Content-Type: " + type);
        problem = null;
        return true;
    }

    /// <summary>
    /// form-data; name="..."; filename="...". Each parameter at most once; name*, and every continuation such as name*0 or
    /// filename*0*, is refused, so only one name can be read from it. A filename or filename* makes the part a file.
    /// <paramref name="written"/> is the value written again from what was read: the name, filename and filename* only.
    /// A name or filename with a quote or backslash is refused, so it can be written back quoted without escapes.
    /// </summary>
    private static bool TryDisposition(string value, out string? name, out bool isFile, out string? written)
    {
        name = null;
        isFile = false;
        written = null;
        string? fileName = null;
        string? extendedFileName = null;
        int i = 0;
        string type = ReadToken(value, ref i);
        if (!string.Equals(type, "form-data", StringComparison.OrdinalIgnoreCase)) return false;
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            SkipSpaces(value, ref i);
            if (i == value.Length) break;
            if (value[i] != ';') return false;
            i++;
            SkipSpaces(value, ref i);
            string key = ReadToken(value, ref i);
            SkipSpaces(value, ref i);
            if (key.Length == 0 || i == value.Length || value[i] != '=' || !seen.Add(key)) return false;
            i++;
            SkipSpaces(value, ref i);
            bool quoted = i < value.Length && value[i] == '"';
            string? text = quoted ? ReadQuoted(value, ref i) : ReadToken(value, ref i);
            if (text is null) return false;
            // name*, name*0, filename*0* and the like: another way to give a name, which a parser may join or prefer
            if (key.Contains('*', StringComparison.Ordinal) && !string.Equals(key, "filename*", StringComparison.OrdinalIgnoreCase)) return false;
            if (string.Equals(key, "name", StringComparison.OrdinalIgnoreCase)) name = text;
            else if (string.Equals(key, "filename", StringComparison.OrdinalIgnoreCase)) fileName = text;
            else if (string.Equals(key, "filename*", StringComparison.OrdinalIgnoreCase))
            {
                // charset'language'percent-encoded: token characters only, written back as it came
                if (quoted || text.Length == 0) return false;
                extendedFileName = text;
            }
        }
        if (name is not { Length: > 0 } || !Quotable(name) || (fileName is not null && !Quotable(fileName))) return false;
        isFile = fileName is not null || extendedFileName is not null;
        written = "form-data; name=\"" + name + "\"" + (fileName is null ? "" : "; filename=\"" + fileName + "\"") + (extendedFileName is null ? "" : "; filename*=" + extendedFileName);
        return true;
    }

    /// <summary>True when a value can be written in quotes as it is: no quote, backslash or control character.</summary>
    private static bool Quotable(string text) => !text.Any(static c => c is '"' or '\\' or < ' ' or (char)0x7F);

    private static void SkipSpaces(string value, ref int i)
    {
        while (i < value.Length && value[i] is ' ' or '\t') i++;
    }

    private static string ReadToken(string value, ref int i)
    {
        int start = i;
        while (i < value.Length && value[i] is > ' ' and not ';' and not '=' and not '"' and < (char)0x7F) i++;
        return value[start..i];
    }

    /// <summary>A quoted string with backslash escapes, or null when it doesn't end.</summary>
    private static string? ReadQuoted(string value, ref int i)
    {
        StringBuilder text = new();
        for (i++; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '"')
            {
                i++;
                return text.ToString();
            }
            if (c == '\\')
            {
                if (++i == value.Length) return null;
                c = value[i];
            }
            text.Append(c);
        }
        return null;
    }

    /// <summary>files[n], or file, file1 and so on as older libraries name them.</summary>
    private static bool IsFileName(string name)
    {
        if (name.StartsWith("files[", StringComparison.Ordinal) && name.EndsWith(']'))
        {
            string number = name[6..^1];
            return number.Length is > 0 and <= 4 && number.All(char.IsAsciiDigit);
        }
        return name.StartsWith("file", StringComparison.Ordinal) && name.Length <= 8 && name[4..].All(char.IsAsciiDigit);
    }

    private static bool Fail(string reason, out string? problem)
    {
        problem = reason;
        return false;
    }
}

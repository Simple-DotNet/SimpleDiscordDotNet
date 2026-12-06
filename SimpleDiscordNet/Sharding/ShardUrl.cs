namespace SimpleDiscordNet.Sharding;

/// <summary>
/// Normalizes the URLs nodes use to reach each other.
/// </summary>
internal static class ShardUrl
{
    /// <summary>
    /// Removes trailing slashes, so appending "/heartbeat" can't produce a path that matches no route.
    /// </summary>
    public static string Normalize(string url) => url.TrimEnd('/');

    /// <summary>
    /// Turns a listen address into one other nodes can call. Hosts that mean "every address", such as
    /// http://+:8080/, http://*:8080/, http://0.0.0.0:8080/ and http://[::]:8080/, are only valid for listening,
    /// so they are replaced with this machine's name.
    /// </summary>
    public static string ToAdvertised(string listenUrl)
        => ToAdvertised(listenUrl, Environment.MachineName);

    internal static string ToAdvertised(string listenUrl, string machineName)
    {
        string url = Normalize(listenUrl);
        int start = url.IndexOf("://", StringComparison.Ordinal);
        if (start < 0) return url;
        start += 3;

        // The host runs to the port or path; a bracketed IPv6 host to its closing bracket
        int end = url.Length > start && url[start] == '['
            ? url.IndexOf(']', start) + 1
            : url.IndexOfAny([':', '/'], start);
        if (end <= 0) end = url.Length;
        string host = url[start..end];

        return IsEveryAddress(host) ? url[..start] + machineName + url[end..] : url;
    }

    /// <summary>
    /// The port a listen address names: the number after the host, or the scheme's own (80 for http, 443 for https) when
    /// there is none. Null when the address has no scheme, names no readable number, or names port 0 (the system picks one
    /// at bind time, so the address doesn't say which).
    /// Example: ShardUrl.PortOf("http://+:8080/") is 8080.
    /// </summary>
    public static int? PortOf(string listenUrl)
    {
        string url = Normalize(listenUrl);
        int start = url.IndexOf("://", StringComparison.Ordinal);
        if (start < 0) return null;
        string scheme = url[..start];
        start += 3;

        int end = url.Length > start && url[start] == '['
            ? url.IndexOf(']', start) + 1
            : url.IndexOfAny([':', '/'], start);
        if (end <= 0) end = url.Length;
        if (end >= url.Length || url[end] != ':')
        {
            return scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ? 80
                : scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 443
                : null;
        }

        int digitsEnd = url.IndexOf('/', end);
        string digits = url[(end + 1)..(digitsEnd < 0 ? url.Length : digitsEnd)];
        return int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int port) && port is > 0 and <= 65535
            ? port
            : null;
    }

    private static bool IsEveryAddress(string host)
    {
        if (host is "+" or "*") return true;
        string bare = host.StartsWith('[') && host.EndsWith(']') ? host[1..^1] : host;
        return System.Net.IPAddress.TryParse(bare, out System.Net.IPAddress? address)
               && (address.Equals(System.Net.IPAddress.Any) || address.Equals(System.Net.IPAddress.IPv6Any));
    }
}

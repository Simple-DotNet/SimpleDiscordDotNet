using System.Net;
using System.Net.Sockets;

namespace SimpleDiscordNet.Web;

/// <summary>
/// Where a <see cref="WebServer"/> listens, read from an address such as https://+:9443/ or http://localhost:8080/.
/// + and * (and 0.0.0.0 or [::]) listen on every address of the machine, localhost on the loopback addresses only,
/// an IP address on that address only. Any other host name listens on every address. Only the root path is served.
/// </summary>
internal sealed record ListenAddress
{
    public required bool Secure { get; init; }
    public required int Port { get; init; }

    /// <summary>The addresses to bind, the first one first. Every server address on the machine is one dual-mode IPv6 socket.</summary>
    public required IReadOnlyList<IPAddress> Addresses { get; init; }

    public static ListenAddress Parse(string address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        string text = address.Trim();
        string host;
        int schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0) throw new ArgumentException($"'{address}' isn't an http:// or https:// address.", nameof(address));
        string scheme = text[..schemeEnd].ToLowerInvariant();
        bool secure = scheme switch
        {
            "https" => true,
            "http" => false,
            _ => throw new ArgumentException($"'{address}' isn't an http:// or https:// address.", nameof(address))
        };

        // Uri can't read + or * as a host, so they are swapped for a name first
        string rest = text[(schemeEnd + 3)..];
        bool wildcard = rest.StartsWith('+') || rest.StartsWith('*');
        string forUri = wildcard ? $"{scheme}://wildcard.invalid{rest[1..]}" : text;
        if (!Uri.TryCreate(forUri, UriKind.Absolute, out Uri? uri))
            throw new ArgumentException($"'{address}' isn't an address.", nameof(address));
        if (uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException($"'{address}' must be just the scheme, host and port, such as https://+:9443/.", nameof(address));
        host = uri.Host;

        List<IPAddress> addresses = [];
        if (wildcard || host is "0.0.0.0" or "[::]" or "::")
        {
            addresses.Add(Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any);
        }
        else if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            addresses.Add(IPAddress.Loopback);
            if (Socket.OSSupportsIPv6) addresses.Add(IPAddress.IPv6Loopback);
        }
        else if (IPAddress.TryParse(host.Trim('[', ']'), out IPAddress? ip))
        {
            addresses.Add(ip);
        }
        else
        {
            addresses.Add(Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any);
        }

        return new ListenAddress { Secure = secure, Port = uri.Port, Addresses = addresses };
    }
}

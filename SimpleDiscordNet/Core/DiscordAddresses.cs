namespace SimpleDiscordNet.Core;

/// <summary>
/// Where the bot sends REST calls and opens gateway connections, and whether it goes through the system proxy. By
/// default Discord itself; another server can be set with <c>WithApiBaseUrl</c> and <c>WithGatewayUrl</c>
/// (http/https and ws/wss), and the system proxy skipped with <c>WithProxy(false)</c>.
/// </summary>
internal sealed record DiscordAddresses
{
    public const string DefaultRest = "https://discord.com/api/v10";
    public const string DefaultGateway = "wss://gateway.discord.gg";

    /// <summary>The query every gateway connection adds: API version 10 and JSON encoding.</summary>
    public const string GatewayQuery = "?v=10&encoding=json";

    public static DiscordAddresses Default { get; } = new()
    {
        Rest = DefaultRest,
        Gateway = new Uri(DefaultGateway + "/" + GatewayQuery),
        CustomGateway = false,
        UseProxy = true
    };

    /// <summary>The prefix for every REST route, with no trailing slash. Example: https://discord.com/api/v10</summary>
    public required string Rest { get; init; }

    /// <summary>The full address a gateway connection opens, query included.</summary>
    public required Uri Gateway { get; init; }

    /// <summary>
    /// True when the gateway address was set by the developer. Reconnects then ignore Discord's
    /// resume_gateway_url, which would skip the proxy, and always go back to this address.
    /// </summary>
    public required bool CustomGateway { get; init; }

    /// <summary>True to go through the system proxy (HttpClient.DefaultProxy), the default.</summary>
    public bool UseProxy { get; init; } = true;

    /// <summary>
    /// How the certificate of the server at the custom addresses is trusted (WithHostCertificatePin or
    /// WithHostCertificateFile); null for the system's normal validation.
    /// </summary>
    public HostCertificateTrust? Trust { get; init; }

    /// <summary>
    /// This library's encryption for the custom http:// and ws:// addresses (WithEncryptedPlainConnections); null when
    /// it is off or no custom address is plain.
    /// </summary>
    public HostEncryptionClient? Encryption { get; init; }

    /// <summary>
    /// Checks the given addresses and fills in Discord's for those left null.
    /// Throws <see cref="ArgumentException"/> for an address that isn't absolute, isn't http/https (REST) or ws/wss
    /// (gateway), or has a query, fragment or user name in it, and for a certificate pin or file that can't be used
    /// (see <see cref="HostCertificateTrust.Create"/>).
    /// </summary>
    public static DiscordAddresses Resolve(string? rest, string? gateway, bool useProxy = true, string? certificatePin = null, string? certificateFile = null,
        bool encryptPlain = false)
    {
        if (rest is null && gateway is null)
        {
            if (certificatePin is not null || certificateFile is not null) HostCertificateTrust.Create(certificatePin, certificateFile, []); // throws: no custom address
            // Discord's addresses are https and wss, so encryptPlain has nothing to do
            return useProxy ? Default : Default with { UseProxy = false };
        }

        string restBase = rest is null ? DefaultRest : Check(rest, "https", "http", nameof(rest), "API base URL").TrimEnd('/');
        string gatewayBase = gateway is null ? DefaultGateway : Check(gateway, "wss", "ws", nameof(gateway), "gateway URL").TrimEnd('/');
        List<Uri> custom = [];
        if (rest is not null) custom.Add(new Uri(restBase));
        if (gateway is not null) custom.Add(new Uri(gatewayBase));
        return new DiscordAddresses
        {
            Rest = restBase,
            Gateway = new Uri(gatewayBase + "/" + GatewayQuery),
            CustomGateway = gateway is not null,
            UseProxy = useProxy,
            Trust = HostCertificateTrust.Create(certificatePin, certificateFile, custom),
            Encryption = HostEncryptionClient.Create(encryptPlain, rest is null ? null : restBase, gateway is null ? null : new Uri(gatewayBase))
        };
    }

    /// <summary>
    /// The custom addresses where the bot token would travel in the clear: http:// or ws://, not on this machine
    /// (loopback), with this library's encryption (WithEncryptedPlainConnections) off. Scheme, host and port only.
    /// Empty when there are none, which is always so for Discord's own addresses.
    /// </summary>
    internal IReadOnlyList<string> PlainRemoteAddresses()
    {
        if (Encryption is not null) return [];
        List<string> plain = [];
        if (!string.Equals(Rest, DefaultRest, StringComparison.Ordinal) && Uri.TryCreate(Rest, UriKind.Absolute, out Uri? rest) && IsPlainRemote(rest))
            plain.Add(rest.GetLeftPart(UriPartial.Authority));
        if (CustomGateway && IsPlainRemote(Gateway))
            plain.Add(Gateway.GetLeftPart(UriPartial.Authority));
        return plain;
    }

    private static bool IsPlainRemote(Uri uri)
        => uri.Scheme is "http" or "ws" && !uri.IsLoopback;

    private static string Check(string address, string scheme, string plainScheme, string parameter, string what)
    {
        // An address with '@' in it may hold a user name and password, so the messages don't repeat it
        string shown = address.Contains('@') ? "given" : $"'{address}'";
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out Uri? uri))
            throw new ArgumentException($"The {what} {shown} isn't an absolute address.", parameter);
        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException($"The {what} must not contain a user name or password. Give the address without them.", parameter);
        if (!string.Equals(uri.Scheme, scheme, StringComparison.OrdinalIgnoreCase) && !string.Equals(uri.Scheme, plainScheme, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"The {what} must start with {scheme}:// or {plainScheme}://. The address {shown} doesn't.", parameter);
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException($"The {what} {shown} must not have a query or fragment.", parameter);
        return uri.GetLeftPart(UriPartial.Path);
    }
}

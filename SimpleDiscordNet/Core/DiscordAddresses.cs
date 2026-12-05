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
    /// Checks the given addresses and fills in Discord's for those left null.
    /// Throws <see cref="ArgumentException"/> for an address that isn't absolute, isn't http/https (REST) or ws/wss
    /// (gateway), or has a query, fragment or user name in it.
    /// </summary>
    public static DiscordAddresses Resolve(string? rest, string? gateway, bool useProxy = true)
    {
        if (rest is null && gateway is null) return useProxy ? Default : Default with { UseProxy = false };

        string restBase = rest is null ? DefaultRest : Check(rest, "https", "http", nameof(rest), "API base URL").TrimEnd('/');
        string gatewayBase = gateway is null ? DefaultGateway : Check(gateway, "wss", "ws", nameof(gateway), "gateway URL").TrimEnd('/');
        return new DiscordAddresses
        {
            Rest = restBase,
            Gateway = new Uri(gatewayBase + "/" + GatewayQuery),
            CustomGateway = gateway is not null,
            UseProxy = useProxy
        };
    }

    private static string Check(string address, string scheme, string plainScheme, string parameter, string what)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out Uri? uri))
            throw new ArgumentException($"The {what} '{address}' isn't an absolute address.", parameter);
        if (!string.Equals(uri.Scheme, scheme, StringComparison.OrdinalIgnoreCase) && !string.Equals(uri.Scheme, plainScheme, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"The {what} must start with {scheme}:// or {plainScheme}://. '{address}' doesn't.", parameter);
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException($"The {what} '{address}' must not have a query or fragment.", parameter);
        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException($"The {what} '{address}' must not contain a user name or password.", parameter);
        return uri.GetLeftPart(UriPartial.Path);
    }
}

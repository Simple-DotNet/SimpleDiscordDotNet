namespace SimpleDiscordNet.Hosting;

/// <summary>
/// Settings for the built-in host, which lets other bots (clients) run through this bot, each seeing only its own
/// server. Turn it on with builder.WithServerHosting or DiscordBotOptions.ServerHosting, then add clients with
/// bot.Hosting.AddClient. A client is any Discord bot library pointed at the host's addresses: with this library,
/// builder.WithRestAddress(...) and builder.WithGatewayAddress(...).
/// Example: builder.WithServerHosting(new ServerHostingOptions { ListenAddress = "https://+:9443/", PublicAddress = "https://bots.example.com:9443" })
/// </summary>
public sealed record ServerHostingOptions
{
    /// <summary>
    /// Where the host listens, for example https://+:9443/. Only https is accepted, because clients send their keys.
    /// On Windows the port needs a certificate bound with netsh; or put a TLS proxy in front and listen on loopback.
    /// </summary>
    public required string ListenAddress { get; init; }

    /// <summary>
    /// The address clients reach the host at, given to them as their gateway address. Null works it out from ListenAddress.
    /// Example: https://bots.example.com:9443
    /// </summary>
    public string? PublicAddress { get; init; }

    /// <summary>How long a client's session is kept after it disconnects, so it can resume without missing events.</summary>
    public TimeSpan ResumeWindow { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Bytes of events kept per session so a client can resume. Only events the client hasn't confirmed with a heartbeat
    /// are kept, so in steady use this holds the events of one heartbeat interval. A client that misses more than this
    /// starts a new session, as with Discord. 0 turns resuming off. Default 256 KiB, so 10,000 clients use at most about 2.5 GB
    /// and far less in practice.
    /// </summary>
    public int ResumeBufferBytes { get; init; } = 256 * 1024;

    /// <summary>
    /// Bytes of events that may wait to be sent to one connection (or to one <see cref="HostedServer"/>'s handlers). A
    /// client that falls this far behind is disconnected, so a slow client can't hold up the bot or fill its memory.
    /// Default 1 MiB.
    /// </summary>
    public int MaxWaitingBytes { get; init; } = 1024 * 1024;

    /// <summary>How often clients must heartbeat. Discord uses about 41 seconds.</summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromMilliseconds(41_250);

    /// <summary>Largest REST body a client may send, attachments included.</summary>
    public int MaxRequestBytes { get; init; } = 26 * 1024 * 1024;

    /// <summary>
    /// After the host starts, how long clients have to send their command lists again. Until then, the commands
    /// already in a client's server keep working and go to the client; afterwards, any its client didn't send are
    /// removed (they may be the bot's own that a new version removed). A client that comes back later sends its
    /// commands again and they return at once. This library's clients (ForServer) send theirs on every fresh login.
    /// </summary>
    public TimeSpan ClaimWindow { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>For tests only: allows http:// on a loopback address.</summary>
    internal bool AllowPlainLoopback { get; init; }

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(ListenAddress)) throw new ArgumentException("Give the address the host listens on, such as https://+:9443/.", nameof(ListenAddress));
        string listen = ListenAddress.Replace("://+", "://localhost", StringComparison.Ordinal).Replace("://*", "://localhost", StringComparison.Ordinal);
        if (!Uri.TryCreate(listen, UriKind.Absolute, out Uri? uri))
            throw new ArgumentException($"'{ListenAddress}' isn't an address.", nameof(ListenAddress));
        bool plainAllowed = AllowPlainLoopback && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback;
        if (uri.Scheme != Uri.UriSchemeHttps && !plainAllowed)
            throw new ArgumentException("The host must listen on https://, because clients send their keys to it.", nameof(ListenAddress));
        if (PublicAddress is not null && (!Uri.TryCreate(PublicAddress, UriKind.Absolute, out Uri? pub) || (pub.Scheme != Uri.UriSchemeHttps && !(AllowPlainLoopback && pub.IsLoopback))))
            throw new ArgumentException("PublicAddress must be an https:// address.", nameof(PublicAddress));
        if (ResumeWindow < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ResumeWindow));
        if (ResumeBufferBytes < 0) throw new ArgumentOutOfRangeException(nameof(ResumeBufferBytes));
        if (MaxWaitingBytes < 64 * 1024) throw new ArgumentOutOfRangeException(nameof(MaxWaitingBytes), "Must be at least 64 KiB.");
        if (HeartbeatInterval < TimeSpan.FromSeconds(1)) throw new ArgumentOutOfRangeException(nameof(HeartbeatInterval), "Must be at least 1 second.");
        if (MaxRequestBytes < 1024) throw new ArgumentOutOfRangeException(nameof(MaxRequestBytes));
        if (ClaimWindow < TimeSpan.Zero || ClaimWindow > TimeSpan.FromDays(1)) throw new ArgumentOutOfRangeException(nameof(ClaimWindow), "Must be between 0 and 1 day.");
    }

    /// <summary>The base address clients use, without a trailing slash.</summary>
    internal string BaseAddress()
    {
        if (PublicAddress is not null) return PublicAddress.TrimEnd('/');
        string address = ListenAddress.Replace("://+", "://localhost", StringComparison.Ordinal).Replace("://*", "://localhost", StringComparison.Ordinal);
        return address.TrimEnd('/');
    }
}

/// <summary>A client of the host, as the owner sees it. The key is never shown.</summary>
/// <param name="Name">The name the owner gave it.</param>
/// <param name="GuildId">The one server it runs in.</param>
/// <param name="ConnectedSessions">Its gateway connections open now.</param>
public sealed record HostedClientInfo(string Name, ulong GuildId, int ConnectedSessions);

/// <summary>A client connected to or disconnected from the host. Raised on bot.Hosting.</summary>
public sealed record HostedClientEvent
{
    /// <summary>The client's name.</summary>
    public required string Name { get; init; }

    /// <summary>Its server.</summary>
    public required ulong GuildId { get; init; }

    /// <summary>Why it disconnected, if it did.</summary>
    public string? Reason { get; init; }
}

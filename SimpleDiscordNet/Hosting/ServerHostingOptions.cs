using System.Security.Cryptography.X509Certificates;

namespace SimpleDiscordNet.Hosting;

/// <summary>
/// Settings for the built-in host, which lets other bots (clients) run through this bot, each seeing only its own
/// server. Turn it on with builder.WithServerHosting or DiscordBotOptions.ServerHosting, then add clients with
/// bot.Hosting.AddClient. A client is any Discord bot library pointed at the host's addresses: with this library,
/// builder.WithApiBaseUrl(...) and builder.WithGatewayUrl(...).
/// Example: builder.WithServerHosting(new ServerHostingOptions { ListenAddress = "https://+:9443/", PublicAddress = "https://bots.example.com:9443", CertificatePath = "/etc/letsencrypt/live/bots.example.com/fullchain.pem", CertificateKeyPath = "/etc/letsencrypt/live/bots.example.com/privkey.pem" })
/// </summary>
public sealed record ServerHostingOptions
{
    /// <summary>
    /// Where the host listens, for example https://+:9443/: scheme, host and port only, no path. + or * (or 0.0.0.0,
    /// [::]) listens on every address of the machine, and then <see cref="PublicAddress"/> is required, so clients are
    /// told where to reach the host; localhost listens on this machine only, an IP address on that address. Any other
    /// host name, such as https://bots.example.com:9443/, also listens on every address of the machine (the name isn't
    /// looked up); it is only the address clients are told when <see cref="PublicAddress"/> isn't set. To listen on one
    /// network only, give that network's IP address. The host serves https itself, the same way on Windows and Linux,
    /// with the certificate set below.
    /// <para>
    /// http:// is accepted on any address too, and then client keys, events and REST calls travel unencrypted: anyone
    /// on the way can read and change them. The host logs a warning at start. Clients of this library can still encrypt
    /// everything over http with builder.WithEncryptedPlainConnections(); set <see cref="RequireEncryption"/> to take
    /// only those. Any other Discord library connects over plain http as it is.
    /// </para>
    /// </summary>
    public required string ListenAddress { get; init; }

    /// <summary>
    /// The certificate file: PEM (.pem, .crt, such as Let's Encrypt's fullchain.pem) or PFX (.pfx, .p12). A PEM file
    /// may hold the private key too; otherwise set <see cref="CertificateKeyPath"/>. The files are checked once a minute
    /// and a renewed certificate is used without a restart. Set this, <see cref="Certificate"/> or
    /// <see cref="SelfSignedCertificatePath"/>.
    /// Example: CertificatePath = "/etc/letsencrypt/live/bots.example.com/fullchain.pem"
    /// </summary>
    public string? CertificatePath { get; init; }

    /// <summary>The PEM private key file, when it isn't in <see cref="CertificatePath"/>. Example: "privkey.pem".</summary>
    public string? CertificateKeyPath { get; init; }

    /// <summary>
    /// The password of a PFX file or an encrypted PEM key; null when there is none. With
    /// <see cref="SelfSignedCertificatePath"/>, the password the host encrypts its certificate file with.
    /// </summary>
    public string? CertificatePassword { get; init; }

    /// <summary>
    /// For a host without a certificate from a public authority: the host makes its own self-signed certificate and
    /// keeps it in this PFX file, which it creates (folders included) when missing. Clients of this library trust it
    /// with builder.WithHostCertificatePin (its fingerprint, <see cref="ServerHosting.CertificateFingerprint"/>, also
    /// logged at start) or builder.WithHostCertificateFile (the certificate, <see cref="ServerHosting.ExportCertificatePem"/>).
    /// <list type="bullet">
    /// <item>The certificate is ECDSA P-256, names the host of <see cref="PublicAddress"/> (or <see cref="ListenAddress"/>)
    /// plus localhost, 127.0.0.1 and ::1 when the host listens on loopback or every address, and is valid for 2 years.</item>
    /// <item>It is reused across restarts, so its fingerprint stays the same. It is replaced 30 days before it ends (also
    /// while running), and at start when the file is missing, is damaged or made with another password, or doesn't
    /// name every address above. A file that exists but can't be opened (locked, or no permission) stops the start with
    /// an error and is left as it is. A replaced certificate has a new fingerprint, which is logged as a warning: give it
    /// to the clients. Delete the file and restart to replace it on purpose.</item>
    /// <item>The file holds the private key, encrypted with AES-256 under <see cref="CertificatePassword"/> (an empty
    /// password when that is null). On Linux and macOS it is created readable by its owner only; on Windows it takes the
    /// permissions of its folder, so keep it in a folder only the bot's account can read, or set a password.</item>
    /// </list>
    /// Set this, <see cref="CertificatePath"/> or <see cref="Certificate"/>.
    /// Example: SelfSignedCertificatePath = "/var/lib/mybot/host-certificate.pfx"
    /// </summary>
    public string? SelfSignedCertificatePath { get; init; }

    /// <summary>
    /// A certificate the app loaded itself, with its private key, instead of <see cref="CertificatePath"/>. The app
    /// keeps ownership: the host doesn't dispose it.
    /// </summary>
    public X509Certificate2? Certificate { get; init; }

    /// <summary>
    /// Connections open at once: gateway connections plus REST connections. Further ones are closed when accepted.
    /// Default 20,000, enough for 10,000 clients with a gateway and a REST connection each.
    /// </summary>
    public int MaxConnections { get; init; } = 20_000;

    /// <summary>
    /// Connections one IP address may have open at once; further ones are closed when accepted, so one address can't
    /// take every place in <see cref="MaxConnections"/>. While this is set, one address may also hold at most twelve
    /// times <see cref="MaxRequestBytes"/> of request bodies in memory at once: room for four of the largest bodies, each
    /// counted with the copies the host makes of it (up to 3: as received, decrypted and checked; a JSON body the host
    /// reads is counted for more, see <see cref="MaxJsonBodyBytes"/>, and the room is never less than for two of those at
    /// the largest size). 0 turns both limits off: set 0 when a proxy
    /// in front of the host passes every client on from its own address. Default 2,000: a tenth of the default
    /// MaxConnections, room for 1,000 client bots on one machine with a gateway and a REST connection each.
    /// </summary>
    public int MaxConnectionsPerAddress { get; init; } = 2_000;

    /// <summary>
    /// Replies of 401, 403 or 429 from Discord that a hosted server's client's calls may get in 10 minutes. Discord
    /// blocks the bot's IP address at 10,000 such replies in 10 minutes, and the bot slows every REST call down from
    /// 5,000, so one client calling routes it isn't allowed must not use that up for every server. The client's calls
    /// still waiting for Discord's reply count too, until they are answered, so calls sent at once can't pass the limit
    /// together. Past the limit, the client gets 429 from the host, without a call to Discord, until the count drops. The
    /// calls the host makes to check a client's call (which server a channel is in, for example) and to answer it itself
    /// (its server list, its commands, its emojis, its application and owner) count too. Default 1,000; 0 turns it off.
    /// </summary>
    public int ClientInvalidRequestLimit { get; init; } = 1_000;

    /// <summary>
    /// The address clients reach the host at, given to them as their gateway and REST addresses. Null uses
    /// ListenAddress, which works only when it names the host (localhost, an IP address or a host name); it is required
    /// when ListenAddress is + , *, 0.0.0.0 or [::]. An http:// or https:// address, without a query, fragment or user;
    /// it may differ from the listen address's scheme, for example https when a proxy in front serves https. It may end
    /// in a path, such as https://example.com/bots, for a proxy that serves the host under that path: the host then
    /// answers under that path, and also without it, for a proxy that takes the path off before passing the call on.
    /// Example: https://bots.example.com:9443
    /// </summary>
    public string? PublicAddress { get; init; }

    /// <summary>
    /// On an http:// <see cref="ListenAddress"/>: take only clients using this library's encryption
    /// (builder.WithEncryptedPlainConnections()). Unencrypted REST calls get 401 and unencrypted gateway connections
    /// are closed with 4004 (authentication failed), before any key they send is checked. Default false: every client
    /// is taken, and unencrypted ones travel in the clear.
    /// <para>
    /// No effect on an https:// listen address: https already encrypts every connection, so every client is taken and
    /// this library's encryption isn't offered there (a client that asks for it over https doesn't use it, and doesn't
    /// need to).
    /// </para>
    /// <para>
    /// This can't take back a key that was already sent in the clear: a client that connected without the encryption
    /// (before this was set, or before it turned on WithEncryptedPlainConnections) has sent its key readable on the way,
    /// and the host refuses the call only after it arrived. Give such a client a new key (RemoveClient, then AddClient).
    /// </para>
    /// </summary>
    public bool RequireEncryption { get; init; }

    /// <summary>
    /// Voice state, member and soundboard requests (gateway opcodes 4, 8 and 31) one client may send a minute. They go
    /// out on the shard's connection, whose send budget (about 120 a minute) the bot and every server on that shard
    /// share, so one client can't use it up. A client that sends more is disconnected with 4008 (rate limited), as
    /// Discord does, and resumes. Default 10.
    /// </summary>
    public int ClientGatewayRequestsPerMinute { get; init; } = 10;

    /// <summary>
    /// Keep a live, per-guild copy of the guild's data (guild, channels, threads, roles, emojis, stickers, scheduled
    /// events, soundboard sounds, stage instances and members) built from the bot's gateway events, and answer a hosting
    /// client's login and member request from it: no Discord guild REST calls per login, and member chunks sent in a
    /// compact columnar format to clients that support it.
    /// <para>
    /// The bot needs the Server Members intent for member lists. A client still asks for members the way it always does
    /// (AutoLoadFullGuildData, or its own op 8); nothing is pushed at a client that does not ask. Default false: the
    /// store is not built and behaviour is unchanged.
    /// </para>
    /// </summary>
    public bool CacheGuildData { get; init; }

    /// <summary>
    /// The shortest time between two logins (IDENTIFY) of one client, across its connections. Each login costs the bot
    /// calls to Discord to build the client's server data. A login sooner than this gets opcode 9 (invalid session), as
    /// Discord answers a bot that logs in too fast, and the client tries again. Resuming isn't limited. Default 5
    /// seconds, Discord's own login window; at least 1 second.
    /// </summary>
    public TimeSpan ClientLoginInterval { get; init; } = DiscordLimits.LoginConcurrencyWindow;

    /// <summary>How long a client's session is kept after it disconnects, so it can resume without missing events.</summary>
    public TimeSpan ResumeWindow { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Bytes of events kept per session so a client can resume. Only events the client hasn't confirmed with a heartbeat
    /// are kept, so in steady use this holds the events of one heartbeat interval. A client that misses more than this
    /// starts a new session, as with Discord. 0 turns resuming off. Default 256 KiB. A client may hold up to 8 sessions
    /// (a new login past that ends its oldest), so 10,000 clients with one session each use at most about 2.5 GB, and
    /// at most about 20 GB if every one of them holds 8; far less in practice.
    /// </summary>
    public int ResumeBufferBytes { get; init; } = 256 * 1024;

    /// <summary>
    /// Bytes of events that may wait to be sent to one connection (or to one <see cref="HostedServer"/>'s handlers). A
    /// client that falls this far behind is disconnected, so a slow client can't hold up the bot or fill its memory.
    /// Default 1 MiB.
    /// </summary>
    public int MaxWaitingBytes { get; init; } = 1024 * 1024;

    /// <summary>
    /// Bytes of a stored member answer that may be queued for one connection, including the binary chunks. Unlike
    /// <see cref="MaxWaitingBytes"/>, a slow client isn't disconnected just because the answer is large: the answer is
    /// streamed within this budget. A larger answer is passed to Discord instead. 0 turns store answers off. Default
    /// 64 MiB.
    /// </summary>
    public int MaxMemberAnswerBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>
    /// How often clients must heartbeat. Discord uses about 41 seconds. At least 1 second and at most 1 hour. A client
    /// that sends nothing for 1.5 times this plus 5 seconds is closed with 4009 (session timed out).
    /// </summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromMilliseconds(41_250);

    /// <summary>The longest <see cref="HeartbeatInterval"/> allowed.</summary>
    internal static readonly TimeSpan MaxHeartbeatInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// Largest REST body a client may send, attachments included. Default 26 MiB; at least 1 KiB and at most
    /// <see cref="MaxRequestBytesLimit"/> (1 GiB). A JSON body the host reads is held to the lower
    /// <see cref="MaxJsonBodyBytes"/>.
    /// </summary>
    public int MaxRequestBytes { get; init; } = 26 * 1024 * 1024;

    /// <summary>The largest <see cref="MaxRequestBytes"/> allowed: 1 GiB, far above any upload Discord takes.</summary>
    public const int MaxRequestBytesLimit = 1024 * 1024 * 1024;

    /// <summary>
    /// Largest JSON body (application/json, or the payload_json part of an upload) a client may send for the host to
    /// read, in bytes; a larger one is refused with 413 before any of it is read. The host reads the JSON of a message,
    /// thread, webhook, interaction reply, stage or soundboard call, and of a client's command and emoji calls, to check
    /// it, and reading a body takes much more memory than the body: for text made of tiny values (such as "[],[],") up to
    /// 34 times its size (the most measured is 33.5 times). The host therefore takes 36 times a JSON body's size from the room for request bodies in
    /// memory before it reads it (MaxConnectionsPerAddress describes that room), and answers 503 with Retry-After when
    /// there is none. A body that is forwarded without being read (a server's settings, with an icon as base64 text,
    /// for example) and an upload's files are not counted here: they are held to <see cref="MaxRequestBytes"/>.
    /// Default 4 MiB, well above what Discord takes in a message (2,000 characters of content and 6,000 across the
    /// embeds), and above a bulk overwrite of the most commands Discord allows (100 chat input, 15 user and 15 message
    /// commands, each with at most 8,000 characters of names, descriptions and values: about 1 MB of text, before the JSON
    /// around it and the localizations, of which Discord counts only the longest of each field). Raise it if a client's
    /// command list is refused with 413. At least 1 KiB and at most <see cref="MaxRequestBytesLimit"/>; a value above
    /// <see cref="MaxRequestBytes"/> has no effect. Not applied to the owner's own code (<see cref="HostedServer"/>).
    /// </summary>
    public int MaxJsonBodyBytes { get; init; } = DefaultMaxJsonBodyBytes;

    /// <summary>The default of <see cref="MaxJsonBodyBytes"/>: 4 MiB.</summary>
    internal const int DefaultMaxJsonBodyBytes = 4 * 1024 * 1024;

    /// <summary>
    /// After the host starts, how long clients have to send their command lists again. Until then, the commands
    /// already in a client's server keep working and go to the client; afterwards, any its client didn't send are
    /// removed (they may be the bot's own that a new version removed). A client that comes back later sends its
    /// commands again and they return at once. This library's clients (ForServer) send theirs on every fresh login.
    /// </summary>
    public TimeSpan ClaimWindow { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Application emojis every client sees (read-only for them), by ID. A client sees these, the ones assigned to it
    /// (<see cref="HostedClientEmojis.AssignedIds"/>) and its own uploads; nothing else of the application's emojis.
    /// Empty by default: a client then sees only what is assigned to it and its own uploads.
    /// Example: SharedEmojiIds = [123456789012345678]
    /// </summary>
    public IReadOnlyList<ulong> SharedEmojiIds { get; init; } = [];

    /// <summary>
    /// A gateway connection that hasn't had an IDENTIFY or RESUME accepted this long after HELLO is closed with 4003, so
    /// a connection without a key can't hold a place. An IDENTIFY counts as accepted as soon as its key is known and the
    /// login may start, so a login whose READY is still being built isn't cut. 20 seconds: far more than a client needs
    /// to answer HELLO.
    /// </summary>
    internal TimeSpan IdentifyTimeout { get; init; } = TimeSpan.FromSeconds(20);

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(ListenAddress)) throw new ArgumentException("Give the address the host listens on, such as https://+:9443/.", nameof(ListenAddress));
        Web.ListenAddress listen;
        try
        {
            listen = Web.ListenAddress.Parse(ListenAddress); // the same reading the server uses: no path, query or user
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException(ex.Message, nameof(ListenAddress), ex);
        }
        if (listen.Secure && Certificate is null && string.IsNullOrWhiteSpace(CertificatePath) && string.IsNullOrWhiteSpace(SelfSignedCertificatePath))
            throw new ArgumentException("The host serves https, so set CertificatePath (PEM or PFX), Certificate, or SelfSignedCertificatePath for a certificate the host makes itself.", nameof(CertificatePath));
        // Checked here, before anything is loaded or a self-signed certificate file is written
        if (!listen.Secure && (Certificate is not null || CertificatePath is not null || CertificateKeyPath is not null || SelfSignedCertificatePath is not null))
            throw new ArgumentException($"'{ListenAddress}' is http, so a certificate wouldn't be used: use https:// to serve one, or leave the certificate settings out.", nameof(ListenAddress));
        if (SelfSignedCertificatePath is not null)
        {
            if (string.IsNullOrWhiteSpace(SelfSignedCertificatePath))
                throw new ArgumentException("Give the file the self-signed certificate is kept in, such as host-certificate.pfx.", nameof(SelfSignedCertificatePath));
            if (Certificate is not null || CertificatePath is not null)
                throw new ArgumentException("Set one of CertificatePath, Certificate and SelfSignedCertificatePath.", nameof(SelfSignedCertificatePath));
            if (CertificateKeyPath is not null)
                throw new ArgumentException("A self-signed certificate keeps its key in its own file, so CertificateKeyPath isn't used with SelfSignedCertificatePath.", nameof(CertificateKeyPath));
        }
        if (PublicAddress is null && ListensOnEveryAddress(ListenAddress))
            throw new ArgumentException($"'{ListenAddress}' listens on every address, so clients can't be told where to reach the host: set PublicAddress, such as https://bots.example.com:9443.", nameof(PublicAddress));
        if (ClientGatewayRequestsPerMinute < 1) throw new ArgumentOutOfRangeException(nameof(ClientGatewayRequestsPerMinute), "Must be at least 1.");
        if (ClientLoginInterval < TimeSpan.FromSeconds(1)) throw new ArgumentOutOfRangeException(nameof(ClientLoginInterval), "Must be at least 1 second.");
        if (Certificate is not null && CertificatePath is not null)
            throw new ArgumentException("Set CertificatePath or Certificate, not both.", nameof(Certificate));
        // A loaded certificate already has its key: a key file or password would be ignored without a word
        if (Certificate is not null && CertificateKeyPath is not null)
            throw new ArgumentException("Certificate already holds its private key, so CertificateKeyPath isn't used with it: leave it out.", nameof(CertificateKeyPath));
        if (Certificate is not null && CertificatePassword is not null)
            throw new ArgumentException("Certificate is already loaded, so CertificatePassword isn't used with it: leave it out.", nameof(CertificatePassword));
        if (Certificate is { HasPrivateKey: false })
            throw new ArgumentException("The certificate has no private key, so it can't serve https.", nameof(Certificate));
        if (MaxConnections < 1) throw new ArgumentOutOfRangeException(nameof(MaxConnections));
        if (MaxConnectionsPerAddress < 0) throw new ArgumentOutOfRangeException(nameof(MaxConnectionsPerAddress), "Must be 0 (no limit) or more.");
        if (ClientInvalidRequestLimit < 0) throw new ArgumentOutOfRangeException(nameof(ClientInvalidRequestLimit), "Must be 0 (no limit) or more.");
        if (PublicAddress is not null)
        {
            if (!Uri.TryCreate(PublicAddress.Trim(), UriKind.Absolute, out Uri? pub) || (pub.Scheme != Uri.UriSchemeHttps && pub.Scheme != Uri.UriSchemeHttp))
                throw new ArgumentException("PublicAddress must be an http:// or https:// address.", nameof(PublicAddress));
            // The addresses clients are given are made by adding /api/v10 and /gateway to it, so a query, fragment or
            // user part would end up in the middle of them
            if (pub.Query.Length > 0 || pub.Fragment.Length > 0 || pub.UserInfo.Length > 0)
                throw new ArgumentException("PublicAddress is a scheme, host, port and optionally a path, with no query, fragment or user, such as https://bots.example.com:9443.", nameof(PublicAddress));
        }
        if (ResumeWindow < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ResumeWindow));
        if (ResumeBufferBytes < 0) throw new ArgumentOutOfRangeException(nameof(ResumeBufferBytes));
        if (MaxWaitingBytes < 64 * 1024) throw new ArgumentOutOfRangeException(nameof(MaxWaitingBytes), "Must be at least 64 KiB.");
        if (MaxMemberAnswerBytes < 0) throw new ArgumentOutOfRangeException(nameof(MaxMemberAnswerBytes));
        // Sent to clients in milliseconds as a 32-bit number, and the host waits 1.5 times it before closing a silent client
        if (HeartbeatInterval < TimeSpan.FromSeconds(1) || HeartbeatInterval > MaxHeartbeatInterval)
            throw new ArgumentOutOfRangeException(nameof(HeartbeatInterval), "Must be between 1 second and 1 hour.");
        if (MaxRequestBytes is < 1024 or > MaxRequestBytesLimit) throw new ArgumentOutOfRangeException(nameof(MaxRequestBytes), "Must be between 1 KiB and 1 GiB.");
        if (MaxJsonBodyBytes is < 1024 or > MaxRequestBytesLimit) throw new ArgumentOutOfRangeException(nameof(MaxJsonBodyBytes), "Must be between 1 KiB and 1 GiB.");
        if (ClaimWindow < TimeSpan.Zero || ClaimWindow > TimeSpan.FromDays(1)) throw new ArgumentOutOfRangeException(nameof(ClaimWindow), "Must be between 0 and 1 day.");
        if (SharedEmojiIds is null) throw new ArgumentNullException(nameof(SharedEmojiIds));
        if (SharedEmojiIds.Contains(0UL)) throw new ArgumentOutOfRangeException(nameof(SharedEmojiIds), "An emoji ID can't be 0.");
    }

    /// <summary>The base address clients use, without a trailing slash.</summary>
    internal string BaseAddress() => (PublicAddress ?? ListenAddress).Trim().TrimEnd('/');

    /// <summary>
    /// The path <see cref="PublicAddress"/> ends in, as sent in requests (percent-encoded) and without a trailing slash,
    /// such as /bots; null when it has none.
    /// </summary>
    internal string? PublicPathPrefix()
    {
        if (PublicAddress is null || !Uri.TryCreate(PublicAddress.Trim(), UriKind.Absolute, out Uri? pub)) return null;
        string path = pub.AbsolutePath.TrimEnd('/');
        return path.Length == 0 ? null : path;
    }

    /// <summary>
    /// The names a self-signed certificate is made for: the host of the address clients use, the host the listen address
    /// names (when it names one), and localhost, 127.0.0.1 and ::1 when the host listens on loopback or every address.
    /// </summary>
    internal (IReadOnlyList<string> DnsNames, IReadOnlyList<System.Net.IPAddress> IpAddresses) SelfSignedNames()
    {
        List<string> dns = [];
        List<System.Net.IPAddress> ips = [];
        void Add(string host)
        {
            host = host.Trim('[', ']');
            if (host.Length == 0) return;
            if (System.Net.IPAddress.TryParse(host, out System.Net.IPAddress? ip))
            {
                if (!ips.Contains(ip)) ips.Add(ip);
            }
            else if (!dns.Contains(host, StringComparer.OrdinalIgnoreCase))
            {
                dns.Add(host.ToLowerInvariant());
            }
        }

        string clientBase = BaseAddress();
        if (!ListensOnEveryAddress(clientBase) && Uri.TryCreate(clientBase, UriKind.Absolute, out Uri? reached)) Add(reached.IdnHost);
        if (!ListensOnEveryAddress(ListenAddress) && Uri.TryCreate(ListenAddress.Trim(), UriKind.Absolute, out Uri? named)) Add(named.IdnHost);
        Web.ListenAddress listen = Web.ListenAddress.Parse(ListenAddress);
        if (listen.Addresses.Any(static a => System.Net.IPAddress.IsLoopback(a) || a.Equals(System.Net.IPAddress.Any) || a.Equals(System.Net.IPAddress.IPv6Any)))
        {
            Add("localhost");
            Add("127.0.0.1");
            Add("::1");
        }
        return (dns, ips);
    }

    /// <summary>+, *, 0.0.0.0 or [::] as the host: an address no client can use.</summary>
    private static bool ListensOnEveryAddress(string listenAddress)
    {
        string text = listenAddress.Trim();
        int schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
        string rest = schemeEnd < 0 ? text : text[(schemeEnd + 3)..];
        if (rest.StartsWith('+') || rest.StartsWith('*')) return true;
        return Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) && uri.Host is "0.0.0.0" or "[::]";
    }
}

/// <summary>
/// Who owns a hosted client's bot, as the client is told when it reads its application (GET /applications/@me or
/// /oauth2/applications/@me). A client never sees the host's own owner or team: without this, the answer has no owner
/// and no team. This library's [RequireOwner] check on the client reads these.
/// Example: bot.Hosting!.AddClient(key, guildId, "Customer 42", new HostedClientOwner(customerUserId));
/// </summary>
/// <param name="UserId">The Discord user who owns the client: the application's owner as the client sees it.</param>
/// <param name="TeamMemberIds">
/// Optional: more users who count as owners, given to the client as a team (owned by <paramref name="UserId"/>, every
/// member an admin), as Discord describes a team-owned application. At most 25, as a Discord team.
/// </param>
public sealed record HostedClientOwner(ulong UserId, IReadOnlyList<ulong>? TeamMemberIds = null)
{
    /// <summary>The most team members, as Discord allows in a team.</summary>
    public const int MaxTeamMembers = 25;

    internal void Validate()
    {
        if (UserId == 0) throw new ArgumentOutOfRangeException(nameof(UserId), "A user ID can't be 0.");
        if (TeamMemberIds is null) return;
        if (TeamMemberIds.Count > MaxTeamMembers) throw new ArgumentOutOfRangeException(nameof(TeamMemberIds), $"A team has at most {MaxTeamMembers} members.");
        if (TeamMemberIds.Contains(0UL)) throw new ArgumentOutOfRangeException(nameof(TeamMemberIds), "A user ID can't be 0.");
    }
}

/// <summary>
/// A hosted client's application emojis. The host answers a client's emoji calls itself: the client sees the emojis
/// assigned to it here, the host's <see cref="ServerHostingOptions.SharedEmojiIds"/> and its own uploads, and nothing
/// else. It may upload emojis, which the host names <c>{Prefix}_{name}</c> (its uploads are the application's emojis
/// whose names start that way, so the host stores nothing), and rename or delete its own uploads only. Without
/// <see cref="Prefix"/> it can't upload and has no uploads.
/// Example: bot.Hosting!.AddClient(key, guildId, "Customer 42", emojis: new HostedClientEmojis("c42", [partyEmojiId]));
/// </summary>
/// <param name="Prefix">
/// What the client's uploads are named with: 1 to <see cref="MaxPrefixLength"/> letters and digits, different for each
/// client (compared without regard to case). It must stay the same across restarts, or the client loses sight of its
/// uploads, so pick it, such as from your own customer number. Every application emoji named <c>{Prefix}_...</c> counts
/// as the client's upload, including one the owner made with such a name: the client sees it and may rename or delete
/// it. Don't give the owner's own emojis a name that starts with a client's prefix and an underscore.
/// </param>
/// <param name="AssignedIds">Application emojis the client sees, read-only for it, by ID.</param>
/// <param name="MaxUploads">
/// The most uploads the client may have at once; <see cref="DefaultMaxUploads"/> unless set. The application holds at
/// most <see cref="ServerHosting.MaxApplicationEmojis"/> emojis for the owner and every client together.
/// </param>
public sealed record HostedClientEmojis(string? Prefix = null, IReadOnlyList<ulong>? AssignedIds = null, int MaxUploads = HostedClientEmojis.DefaultMaxUploads)
{
    /// <summary>The longest prefix: short, so the name a client picks keeps most of Discord's 32 characters.</summary>
    public const int MaxPrefixLength = 6;

    /// <summary>
    /// Uploads per client unless set: 10, so a few hundred clients with uploads still fit in the application's emojis
    /// with room left for the owner's.
    /// </summary>
    public const int DefaultMaxUploads = 10;

    internal void Validate()
    {
        if (Prefix is not null && (Prefix.Length is 0 or > MaxPrefixLength || !Prefix.All(char.IsAsciiLetterOrDigit)))
            throw new ArgumentException($"An emoji prefix is 1 to {MaxPrefixLength} letters and digits.", nameof(Prefix));
        if (AssignedIds is not null && AssignedIds.Contains(0UL)) throw new ArgumentOutOfRangeException(nameof(AssignedIds), "An emoji ID can't be 0.");
        if (MaxUploads < 0) throw new ArgumentOutOfRangeException(nameof(MaxUploads), "Must be 0 (no uploads) or more.");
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

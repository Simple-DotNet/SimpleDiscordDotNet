using System.Text.Json;
using SimpleDiscordNet.Logging;
using SimpleDiscordNet.Sharding;

namespace SimpleDiscordNet;

/// <summary>
/// Configuration options for constructing <see cref="DiscordBot"/> via DI or factories.
/// </summary>
public sealed record DiscordBotOptions
{
    /// <summary>Bot token. Required.</summary>
    public string Token { get; init; } = string.Empty;

    /// <summary>Gateway intents. Defaults to Guilds | GuildMessages | DirectMessages | MessageContent.</summary>
    public DiscordIntents Intents { get; init; } = DiscordIntents.Guilds | DiscordIntents.GuildMessages | DiscordIntents.DirectMessages | DiscordIntents.MessageContent;

    /// <summary>System.Text.Json options. Defaults to source-generated DiscordJsonContext with case-insensitive props.</summary>
    public JsonSerializerOptions JsonOptions { get; init; } = new(Serialization.DiscordJsonContext.Default.Options)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = Serialization.DiscordJsonContext.Default
    };

    /// <summary>Optional time provider for testing or customization.</summary>
    public TimeProvider? TimeProvider { get; init; }

    /// <summary>Services for this bot's handler class constructors; each bot has its own instance of each class. The bot itself is always available.</summary>
    public IServiceProvider? Services { get; init; }

    /// <summary>
    /// Preload the server list into the cache on start with REST calls. Off by default, like the builder
    /// (WithPreloadOnStart); the cache fills from Discord's server events either way. Ignored in raw mode, and on a
    /// distributed coordinator (it runs no shard). A distributed worker runs the preload once, when its first shard exists,
    /// and keeps the servers of the shards it runs by then: the servers of a shard it is given later are filled by their
    /// GUILD_CREATE, and their members are not preloaded.
    /// </summary>
    public bool PreloadGuilds { get; init; }

    /// <summary>Preload every server's channels into the cache on start with REST calls. Off by default.</summary>
    public bool PreloadChannels { get; init; }

    /// <summary>Preload every server's members on start with REST calls. Needs the GuildMembers intent and can be heavy. Off by default.</summary>
    public bool PreloadMembers { get; init; }

    /// <summary>
    /// When enabled (default), the bot will automatically load complete guild data after receiving GUILD_CREATE.
    /// This includes fetching missing channels (if not in payload), requesting full member list (via gateway chunking),
    /// and ensuring all roles/emojis are cached. A GuildReady event will fire when loading is complete.
    /// Disable this if you want to manually control data loading or only need partial guild data.
    /// Requires appropriate intents (GuildMembers for full member list).
    /// </summary>
    public bool AutoLoadFullGuildData { get; init; } = true;

    /// <summary>
    /// Where the bot registers its attribute commands: Global (the default) or PerServer. See
    /// DiscordBot.Builder.WithCommandRegistration.
    /// </summary>
    public Commands.CommandRegistration CommandRegistration { get; init; } = Commands.CommandRegistration.Global;

    /// <summary>
    /// Optional log sink to mirror internal logs to your application (e.g., to ILogger).
    /// This is in addition to the global DiscordEvents.Log event.
    /// </summary>
    public Action<LogMessage>? LogSink { get; init; }

    /// <summary>
    /// Minimum log level to emit from the library. Messages below this level are ignored.
    /// Defaults to <see cref="LogLevel.Trace"/> (emit everything) to preserve previous behavior.
    /// </summary>
    public LogLevel MinimumLogLevel { get; init; } = LogLevel.Trace;

    /// <summary>
    /// Sharding mode: SingleProcess (all shards in one process) or Distributed (shards across multiple machines).
    /// Example: ShardMode = ShardMode.Distributed
    /// </summary>
    public ShardMode ShardMode { get; init; } = ShardMode.SingleProcess;

    /// <summary>
    /// For Distributed sharding, the coordinator's address (e.g., "http://192.168.1.100:8443/"), which also decides this
    /// process's role: set, this process is a worker that registers there; null, this process is the coordinator.
    /// Example: CoordinatorUrl = "http://192.168.1.100:8443/"
    /// </summary>
    public string? CoordinatorUrl { get; init; }

    /// <summary>
    /// For Distributed sharding, the address this process listens on for the cluster: a worker's (default
    /// "http://+:8080/") or, without <see cref="CoordinatorUrl"/>, the coordinator's (default "http://+:8443/").
    /// Always http://: cluster traffic is signed and encrypted by the cluster itself, so no certificate is needed (https://
    /// is refused). Only the scheme, host and port are given. + or * (or 0.0.0.0 or [::]) listens on every address of the
    /// machine, localhost on the loopback addresses only, an IP address on that address only, and any other host name on
    /// every address. A worker gives the cluster this address to reach it, with this machine's name in place of +, *,
    /// 0.0.0.0 or [::], so that name must reach this machine from the others.
    /// Example: WorkerListenUrl = "http://+:8080/"
    /// </summary>
    public string? WorkerListenUrl { get; init; }

    /// <summary>
    /// For a distributed worker, its unique ID: 1 to 128 characters with no spaces, control characters or invisible
    /// formatting characters, and not "coordinator" (FromOptions throws ArgumentException otherwise). When null, the
    /// machine name and the port of WorkerListenUrl are used (for example "BUILD01-8080"), so a worker that is
    /// started again on the same machine and port is the same member. Two machines with the same name that listen on
    /// the same port get the same ID: set the IDs by hand there, or one of them is refused and runs no shard.
    /// Example: WorkerId = "worker-1"
    /// </summary>
    public string? WorkerId { get; init; }

    /// <summary>
    /// For the distributed coordinator: the smallest number of members (the coordinator and its workers) the cluster has.
    /// A coordinator renews leases only after hearing from more than half of the members it knows, or of this number when
    /// it is larger. Set it to the number of machines the cluster normally runs, so a coordinator that restarts where it
    /// can't reach most of them can't start shards a worker's temporary coordinator already runs. 0 (the default) means no
    /// minimum. Set it too high and no shard starts (this is logged).
    /// Example: MinimumClusterSize = 4
    /// </summary>
    public int MinimumClusterSize { get; init; }

    /// <summary>
    /// For a distributed worker: the most shards the coordinator gives this worker, or null (the default) for no limit.
    /// Shards no worker has room for don't run, so the workers' limits together must cover the shard count. Must be at
    /// least 1 (FromOptions throws ArgumentOutOfRangeException otherwise).
    /// Example: WorkerMaxShards = 16
    /// </summary>
    public int? WorkerMaxShards { get; init; }

    /// <summary>
    /// No longer used. A coordinator process is always the cluster's original coordinator, and workers
    /// start a temporary coordinator themselves when it is lost.
    /// </summary>
    [Obsolete("No longer used. A coordinator process is always the original coordinator; workers take over automatically when it is lost.")]
    public bool IsOriginalCoordinator { get; init; } = false;

    /// <summary>
    /// For SingleProcess sharding, the specific shard ID to run (0-based), with <see cref="TotalShards"/>. It must be
    /// 0 or more and less than TotalShards. Without both set (and without RunAllShards), the bot runs one unsharded
    /// connection. Ignored with RunAllShards. Refused with <see cref="ShardMode"/> Distributed, where the coordinator
    /// decides the shards.
    /// Example: ShardId = 0
    /// </summary>
    public int? ShardId { get; init; }

    /// <summary>
    /// For SingleProcess sharding, the total number of shards; at least 1. With RunAllShards, null uses the count
    /// Discord recommends at start. Without RunAllShards it only counts together with <see cref="ShardId"/>. Refused
    /// with <see cref="ShardMode"/> Distributed, where the coordinator decides the shard count.
    /// Example: TotalShards = 4
    /// </summary>
    public int? TotalShards { get; init; }

    /// <summary>
    /// Optional synchronization context for marshaling observable collection change notifications to a specific thread (typically the UI thread).
    /// This is essential for UI frameworks like WPF, MAUI, and Avalonia that require collection changes to occur on the UI thread.
    /// Example: SynchronizationContext = SynchronizationContext.Current
    /// </summary>
    public SynchronizationContext? SynchronizationContext { get; init; }

    /// <summary>
    /// Enables logging of outgoing gateway payloads at Debug level. Identify and Resume payloads
    /// are hidden because they carry the bot token.
    /// Default is false. Useful for diagnosing Discord 4002 or other gateway issues.
    /// </summary>
    public bool EnableGatewayDebug { get; init; } = false;

    /// <summary>
    /// REST address to use instead of Discord, for a proxy, a host or a test server that speaks Discord's API. The full
    /// prefix the routes follow, API version included; http:// or https://. Null (the default) uses
    /// https://discord.com/api/v10. See DiscordBot.Builder.WithApiBaseUrl.
    /// Example: ApiBaseUrl = "https://bot.example.com/api/v10"
    /// </summary>
    public string? ApiBaseUrl { get; init; }

    /// <summary>
    /// Gateway address to use instead of Discord; ws:// or wss://. Reconnects come back here too. Null (the default)
    /// uses wss://gateway.discord.gg. See DiscordBot.Builder.WithGatewayUrl.
    /// Example: GatewayUrl = "wss://bot.example.com/gateway"
    /// </summary>
    public string? GatewayUrl { get; init; }

    /// <summary>Whether calls to Discord go through the system proxy (HttpClient.DefaultProxy). On by default. See DiscordBot.Builder.WithProxy.</summary>
    public bool UseProxy { get; init; } = true;

    /// <summary>
    /// Trusts the server at <see cref="ApiBaseUrl"/> and <see cref="GatewayUrl"/> (such as a host with a self-signed
    /// certificate) by the SHA-256 fingerprint of its certificate: 64 hex digits, any case, colons allowed. Only for
    /// those https:// and wss:// addresses, never Discord's. Null (the default) uses the system's validation. Set this
    /// or <see cref="HostCertificateFile"/>. See DiscordBot.Builder.WithHostCertificatePin.
    /// Example: HostCertificatePin = "3A:F1:..." (the host's ServerHosting.CertificateFingerprint)
    /// </summary>
    public string? HostCertificatePin { get; init; }

    /// <summary>
    /// Trusts the server at <see cref="ApiBaseUrl"/> and <see cref="GatewayUrl"/> by a certificate file (PEM or DER,
    /// such as .crt, .cer or .pem): the certificates in it are the only trusted roots for those addresses. Never used for
    /// Discord's addresses, and never added to a system certificate store. Null (the default) uses the system's
    /// validation. Set this or <see cref="HostCertificatePin"/>. See DiscordBot.Builder.WithHostCertificateFile.
    /// Example: HostCertificateFile = "host.crt" (from the host's ServerHosting.ExportCertificatePem)
    /// </summary>
    public string? HostCertificateFile { get; init; }

    /// <summary>
    /// Encrypts everything sent to and from a host (ServerHosting) at a plain http:// <see cref="ApiBaseUrl"/> or ws://
    /// <see cref="GatewayUrl"/>, with this library's own encryption, so the client key, REST calls and events can't be
    /// read or changed on the way. Off by default: plain addresses stay plain. When on, the bot refuses to connect to a
    /// host that doesn't offer it; it never falls back to unencrypted. Only for those custom addresses: https://, wss://
    /// and Discord's addresses are already encrypted and stay as they are. See
    /// DiscordBot.Builder.WithEncryptedPlainConnections.
    /// </summary>
    public bool EncryptPlainConnections { get; init; }

    /// <summary>
    /// With <see cref="ShardMode"/> SingleProcess, runs every shard in this process. <see cref="TotalShards"/>
    /// sets the count; null uses the count Discord recommends at start. <see cref="ShardId"/> is ignored.
    /// Default is false: SingleProcess with ShardId and TotalShards runs that one shard.
    /// </summary>
    public bool RunAllShards { get; init; }

    /// <summary>
    /// Raw mode: every dispatch arrives through bot.RawEventReceived. Interactions are still parsed, so command,
    /// autocomplete, button and modal handlers run, and the interaction and connection events are raised; every other
    /// typed event, the cache, preloads and DiscordContext are off. Default is false. See DiscordBot.Builder.WithRawMode.
    /// </summary>
    public bool RawMode { get; init; }

    /// <summary>
    /// When a server counts as heavy and what is done about it. Null uses the defaults. Change it while running with bot.Traffic.HeavyServers.
    /// </summary>
    public SimpleDiscordNet.Rest.HeavyServerSettings? HeavyServers { get; init; }

    /// <summary>Default settings for channel message queues (bot.EnqueueMessage). Null uses the defaults.</summary>
    public SimpleDiscordNet.Messaging.MessageQueueSettings? MessageQueue { get; init; }

    /// <summary>Turns on the built-in host for client bots (bot.Hosting). Null leaves it off.</summary>
    public SimpleDiscordNet.Hosting.ServerHostingOptions? ServerHosting { get; init; }

    /// <summary>
    /// Assemblies besides the app's own (the entry assembly) whose owner-only handlers ([OnRawEvent], [OnShardConnected]
    /// and the rest) may run. See Builder.TrustAssembly.
    /// </summary>
    public IReadOnlyList<System.Reflection.Assembly>? TrustedAssemblies { get; init; }

    /// <summary>The one Discord server this bot is for (builder.ForServer); null for every server it is in. 0 is refused.</summary>
    public ulong? Server { get; init; }

    /// <summary>
    /// Returns a description of these options without the bot token, so they are safe to log.
    /// </summary>
    public override string ToString()
        => $"{nameof(DiscordBotOptions)} {{ Token = ***, Intents = {Intents}, ShardMode = {ShardMode} }}";
}

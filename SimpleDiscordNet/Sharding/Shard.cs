using System.Text.Json;
using SimpleDiscordNet.Gateway;
using SimpleDiscordNet.Core;
using SimpleDiscordNet.Logging;

namespace SimpleDiscordNet.Sharding;

/// <summary>
/// Represents a single shard connection to Discord's gateway.
/// Wraps a GatewayClient and tracks shard-specific metrics.
/// </summary>
internal sealed class Shard : IDisposable
{
    private static readonly TimeSpan MetricsInterval = TimeSpan.FromSeconds(1);

    private readonly int _shardId;
    private readonly int _totalShards;
    private readonly NativeLogger _logger;
    private readonly GatewayClient _gateway;
    private readonly CancellationTokenSource _metricsCts = new();

    private volatile ShardStatus _status = ShardStatus.Disconnected;
    private volatile int _eventsPerSecond;
    private volatile int _commandsPerSecond;
    private readonly bool _ownsGateway;
    private readonly TimeProvider _time; // measures the per-second rates
    private volatile bool _disposed;

    private EventHandler? _onConnected;
    private EventHandler? _onSessionResumed;
    private EventHandler<Exception?>? _onDisconnected;

    /// <summary>
    /// Creates a new shard wrapper.
    /// Example: new Shard(0, 4, token, intents, json, logger)
    /// </summary>
    /// <param name="identifyGate">Waits for this shard's turn to log in (Discord's max_concurrency pacing).</param>
    /// <param name="identifySent">Called with the shard ID once a login (IDENTIFY) has been written, so the gate can
    /// space the next turn from then.</param>
    public Shard(int shardId, int totalShards, ProtectedToken token, DiscordIntents intents, JsonSerializerOptions json, NativeLogger logger, Action<string>? gatewayDebugLog = null, Func<int, CancellationToken, Task>? identifyGate = null, DiscordAddresses? addresses = null, bool rawMode = false, Action<int>? identifySent = null)
    {
        _shardId = shardId;
        _totalShards = totalShards;
        _logger = logger;
        addresses ??= DiscordAddresses.Default;
        _gateway = new GatewayClient(token, intents, json, shardId, totalShards, gatewayDebugLog, addresses.Gateway, identifyGate, followResumeUrl: !addresses.CustomGateway, rawMode: rawMode, useProxy: addresses.UseProxy, hostTrust: addresses.Trust, hostEncryption: addresses.Encryption, identifySent: identifySent, offerMemberCodec: addresses.CustomGateway);
        _ownsGateway = true;
        _time = TimeProvider.System;

        WireEvents();
        _ = RunMetricsLoopAsync(_metricsCts.Token);
    }

    /// <summary>
    /// Tracks a gateway connection created elsewhere: the bot's single, unsharded gateway, shown as shard 0 of 1.
    /// Dispose stops the tracking and leaves the gateway to its owner.
    /// </summary>
    /// <param name="time">The clock the per-second rates are measured with; the system clock when null.</param>
    public Shard(GatewayClient gateway, int shardId, int totalShards, NativeLogger logger, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _shardId = shardId;
        _totalShards = totalShards;
        _logger = logger;
        _gateway = gateway;
        _ownsGateway = false;

        WireEvents();
        _ = RunMetricsLoopAsync(_metricsCts.Token);
    }

    public int Id => _shardId;
    public int Total => _totalShards;
    public ShardStatus Status => _status;
    public int Latency => _gateway.LatencyMs;
    public int GuildCount => _gateway.GuildCount;
    public int EventsPerSecond => _eventsPerSecond;
    public int CommandsPerSecond => _commandsPerSecond;
    public IReadOnlyList<ulong> GuildIds => _gateway.GetGuildIds();
    public GatewayClient Gateway => _gateway;

    /// <summary>
    /// Opens this shard's connection. The shard reports Connected while it logs in, and Ready once
    /// Discord sends READY. Automatically includes shard info [shard_id, total_shards] in IDENTIFY.
    /// </summary>
    public async Task ConnectAsync(CancellationToken ct)
    {
        _status = ShardStatus.Connecting;
        _logger.Log(LogLevel.Information, $"Shard {_shardId}/{_totalShards}: Connecting to Discord gateway");

        try
        {
            await _gateway.ConnectAsync(ct).ConfigureAwait(false);

            // READY can arrive before this line runs, and must not be overwritten
            if (_status == ShardStatus.Connecting)
                _status = ShardStatus.Connected;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopped on purpose while connecting (a lapsed lease, a changed shard count, or a stopping worker), not a fault
            _status = ShardStatus.Disconnected;
            _logger.Log(LogLevel.Debug, $"Shard {_shardId}/{_totalShards}: Connecting was cancelled");
            throw;
        }
        catch (Exception ex)
        {
            _status = ShardStatus.Failed;
            _logger.Log(LogLevel.Error, $"Shard {_shardId}/{_totalShards}: Connection failed", ex);
            throw;
        }
    }

    /// <summary>
    /// Closes this shard's connection cleanly, so Discord ends the session at once.
    /// </summary>
    public async Task DisconnectAsync()
    {
        _logger.Log(LogLevel.Information, $"Shard {_shardId}/{_totalShards}: Disconnecting");
        await _gateway.DisconnectAsync().ConfigureAwait(false);
        _status = ShardStatus.Disconnected;
    }

    /// <summary>
    /// Returns current shard information for public API. The guild IDs are copied only if they are read.
    /// </summary>
    public ShardInfo ToInfo(string? hostUrl = null)
    {
        return new ShardInfo
        {
            Id = _shardId,
            Total = _totalShards,
            Status = _status,
            GuildCount = _gateway.GuildCount,
            Latency = _gateway.LatencyMs,
            GuildIdSource = _gateway.GetGuildIds,
            EventsPerSecond = _eventsPerSecond,
            CommandsPerSecond = _commandsPerSecond,
            HostUrl = hostUrl
        };
    }

    private void WireEvents()
    {
        // The gateway raises Connected on READY, which is when the shard can be used
        _onConnected = (_, _) =>
        {
            _status = ShardStatus.Ready;
            _logger.Log(LogLevel.Information, $"Shard {_shardId}/{_totalShards}: Ready");
        };
        _gateway.Connected += _onConnected;

        _onSessionResumed = (_, _) =>
        {
            _status = ShardStatus.Ready;
            _logger.Log(LogLevel.Information, $"Shard {_shardId}/{_totalShards}: Session resumed");
        };
        _gateway.SessionResumed += _onSessionResumed;

        _onDisconnected = (_, ex) =>
        {
            // The gateway says whether it will try again. A reconnect Discord asks for (op 7) has no exception.
            // When it won't, no exception means a clean disconnect, and an exception means a close code that
            // must not be retried, such as 4004 (bad token) or 4011 (sharding required).
            ShardStatus status = _gateway.WillReconnect ? ShardStatus.Reconnecting
                : ex is null ? ShardStatus.Disconnected
                : ShardStatus.Failed;
            _status = status;

            if (status == ShardStatus.Failed)
                _logger.Log(LogLevel.Error, $"Shard {_shardId}/{_totalShards}: Stopped and will not reconnect", ex);
            else
                _logger.Log(LogLevel.Warning, $"Shard {_shardId}/{_totalShards}: Disconnected", ex);
        };
        _gateway.Disconnected += _onDisconnected;
    }

    /// <summary>
    /// Turns the gateway's running totals into per-second rates. It runs for the shard's whole life,
    /// so the rates keep updating across disconnects and reconnects.
    /// </summary>
    private async Task RunMetricsLoopAsync(CancellationToken ct)
    {
        long lastEvents = _gateway.DispatchCount;
        long lastCommands = _gateway.InteractionCount;
        long lastTick = _time.GetTimestamp();

        try
        {
            using PeriodicTimer timer = new(MetricsInterval, _time);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                long events = _gateway.DispatchCount;
                long commands = _gateway.InteractionCount;
                double seconds = _time.GetElapsedTime(lastTick).TotalSeconds;
                lastTick = _time.GetTimestamp();

                if (seconds > 0)
                {
                    _eventsPerSecond = (int)Math.Round((events - lastEvents) / seconds);
                    _commandsPerSecond = (int)Math.Round((commands - lastCommands) / seconds);
                }
                lastEvents = events;
                lastCommands = commands;
            }
        }
        catch (OperationCanceledException)
        {
            // Shard disposed
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _metricsCts.Cancel();
        if (_onConnected != null)
            _gateway.Connected -= _onConnected;
        if (_onSessionResumed != null)
            _gateway.SessionResumed -= _onSessionResumed;
        if (_onDisconnected != null)
            _gateway.Disconnected -= _onDisconnected;
        _metricsCts.Dispose();
        if (_ownsGateway)
            _gateway.Dispose();
        _status = ShardStatus.Disconnected;
    }
}

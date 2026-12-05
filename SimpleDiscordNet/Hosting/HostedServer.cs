using System.Text.Json;
using System.Threading.Channels;
using SimpleDiscordNet.Entities;
using SimpleDiscordNet.Events;

namespace SimpleDiscordNet.Hosting;

/// <summary>
/// One server, scoped, from bot.Hosting.Server(guildId): only its events, and REST calls checked the same way as a
/// hosted client's, so code given this object can't reach another server through it.
/// <example>
/// <code>
/// HostedServer server = bot.Hosting!.Server(guildId);
/// server.EventReceived += (_, e) => { if (e.Name == "MESSAGE_CREATE") Console.WriteLine(e.Data); };
/// await server.SendAsync(HttpMethod.Post, $"/channels/{channelId}/messages", """{"content":"hi"}"""u8.ToArray());
/// </code>
/// </example>
/// </summary>
public sealed class HostedServer
{
    private readonly ServerHosting _host;
    private readonly Channel<(string Name, byte[] Data)> _events = Channel.CreateUnbounded<(string, byte[])>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private int _pumping;
    private long _waitingBytes;
    private long _dropped;

    internal HostedServer(ServerHosting host, ulong guildId)
    {
        _host = host;
        GuildId = guildId;
    }

    /// <summary>Events dropped because the handlers fell more than ServerHostingOptions.MaxWaitingBytes behind.</summary>
    public long DroppedEvents => Interlocked.Read(ref _dropped);

    /// <summary>The server.</summary>
    public ulong GuildId { get; }

    /// <summary>
    /// This server's events, as Discord sent them. Handlers run one at a time, in order, off the receive loop.
    /// ShardId is always 0: shard data isn't part of a scoped view.
    /// </summary>
    public event EventHandler<RawGatewayEvent>? EventReceived
    {
        add
        {
            _eventReceived += value;
            if (Interlocked.Exchange(ref _pumping, 1) == 0) _ = Task.Run(PumpAsync);
        }
        remove => _eventReceived -= value;
    }

    private EventHandler<RawGatewayEvent>? _eventReceived;

    /// <summary>
    /// A REST call for this server, checked like a hosted client's: calls aimed at another server are refused with 403.
    /// The route is as Discord documents it, without /api/v10. Error statuses are returned, not thrown.
    /// </summary>
    public Task<RawRestResponse> SendAsync(HttpMethod method, string route, ReadOnlyMemory<byte> jsonBody = default, string? auditReason = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentException.ThrowIfNullOrEmpty(route);
        if (route[0] != '/') throw new ArgumentException("The route must start with '/'.", nameof(route));
        int query = route.IndexOf('?', StringComparison.Ordinal);
        string path = query < 0 ? route : route[..query];
        return _host.CallAsync(GuildId, method.Method, path, query < 0 ? string.Empty : route[query..], jsonBody, jsonBody.IsEmpty ? null : "application/json", auditReason, ct);
    }

    /// <summary>Copies the event only when something is listening, and drops it when the handlers are too far behind.</summary>
    internal void Enqueue(string name, ReadOnlySpan<byte> data)
    {
        if (_eventReceived is null) return;
        if (Interlocked.Add(ref _waitingBytes, data.Length) > _host.Options.MaxWaitingBytes || !_events.Writer.TryWrite((name, data.ToArray())))
        {
            Interlocked.Add(ref _waitingBytes, -data.Length);
            Interlocked.Increment(ref _dropped);
        }
    }

    internal void Stop()
    {
        _events.Writer.TryComplete();
        _cts.Cancel();
    }

    private async Task PumpAsync()
    {
        try
        {
            await foreach ((string name, byte[] data) in _events.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                Interlocked.Add(ref _waitingBytes, -data.Length);
                if (_eventReceived is not { } handlers) continue;
                using JsonDocument doc = JsonDocument.Parse(data);
                RawGatewayEvent e = new() { Name = name, Data = doc.RootElement.Clone(), ShardId = 0 };
                foreach (EventHandler<RawGatewayEvent> handler in handlers.GetInvocationList().Cast<EventHandler<RawGatewayEvent>>())
                {
                    try { handler(this, e); }
                    catch (Exception ex) { DiscordEvents.RaiseError(this, ex); }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping
        }
    }
}

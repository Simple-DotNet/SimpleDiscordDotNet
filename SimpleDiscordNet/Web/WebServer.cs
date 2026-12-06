using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using SimpleDiscordNet.Logging;

namespace SimpleDiscordNet.Web;

/// <summary>Limits a <see cref="WebServer"/> applies to every connection.</summary>
internal sealed record WebServerLimits
{
    /// <summary>Connections open at once. Further ones are closed as soon as they are accepted.</summary>
    public int MaxConnections { get; init; } = 20_000;

    /// <summary>
    /// Connections one IP address may have open at once; further ones are closed as soon as they are accepted. 0: no
    /// limit. An IPv6 address counts by its /64 network (the part one machine is usually given), so one machine can't
    /// pass the limit by using many of its addresses; IPv4 addresses, and IPv4 clients on a dual-mode socket, count alone.
    /// </summary>
    public int MaxConnectionsPerAddress { get; init; }

    /// <summary>Largest request line plus headers.</summary>
    public int MaxHeaderBytes { get; init; } = 32 * 1024;

    public int MaxHeaderCount { get; init; } = 100;

    /// <summary>Time for the TLS handshake.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Time for a request's headers to arrive once its first byte has.</summary>
    public TimeSpan HeaderTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long a kept-alive connection may wait for its next request, once a request on it was authenticated (see
    /// <see cref="WebServerRequest.MarkAuthenticated"/>).
    /// </summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// How long a kept-alive connection on which no request was authenticated (see
    /// <see cref="WebServerRequest.MarkAuthenticated"/>) may wait for its next request, so a caller without a key can't
    /// hold a connection open for long. Null: <see cref="IdleTimeout"/>, for a server whose handler never marks requests.
    /// </summary>
    public TimeSpan? UnauthenticatedIdleTimeout { get; init; }

    /// <summary>Longest wait for more of a body, and for a reply to be taken by the client.</summary>
    public TimeSpan TransferTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The time a body gets on top of what <see cref="MinBodyBytesPerSecond"/> allows: a body must be in by
    /// BodyGrace + (bytes received so far) / MinBodyBytesPerSecond after its reading began, so a client can't hold a
    /// request open by sending a byte now and then. A body that falls behind closes the connection.
    /// </summary>
    public TimeSpan BodyGrace { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The slowest average rate a body may arrive at, after <see cref="BodyGrace"/>. Default 16 KiB a second.</summary>
    public int MinBodyBytesPerSecond { get; init; } = 16 * 1024;

    /// <summary>
    /// Bytes of request bodies being read at once, over every connection. A body is held in memory only as it arrives,
    /// and counted until its request is answered; one that would go over gets 503 and the connection is closed.
    /// </summary>
    public long MaxBodyBytesInFlight { get; init; } = 256L * 1024 * 1024;

    /// <summary>The same as <see cref="MaxBodyBytesInFlight"/> for the connections of one IP address. 0: no limit.</summary>
    public long MaxBodyBytesPerAddress { get; init; }

    /// <summary>Requests on one connection before it is closed.</summary>
    public int MaxRequestsPerConnection { get; init; } = 10_000;

    /// <summary>
    /// How often the server sends an unsolicited pong on an open WebSocket, which keeps it open through proxies and
    /// NAT. No answer is expected, so this doesn't find a client that went away; the host's heartbeats do that.
    /// </summary>
    public TimeSpan WebSocketKeepAlive { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// A small HTTP/1.1 server built only on .NET's own types (Socket, SslStream, WebSocket.CreateFromStream). It serves
/// the host for client bots and the cluster's nodes the same way on Windows and Linux, with no URL reservation and no
/// certificate binding outside the app. Requests are read strictly (see <see cref="HttpRequestHead"/>) and every
/// stage has a size or time limit. The handler sees a request's headers before its body, so it can refuse a request
/// without reading what was sent.
/// </summary>
internal sealed class WebServer : IAsyncDisposable
{
    private readonly ListenAddress _address;
    private readonly ServerCertificate? _certificate;
    private readonly Func<WebServerRequest, CancellationToken, Task> _handler;
    private readonly NativeLogger? _logger;
    private readonly CancellationTokenSource _cts = new();
    // Read once, so code still running after DisposeAsync (which disposes _cts) can use the token
    private readonly CancellationToken _stopping;
    private readonly ConcurrentDictionary<WebConnection, byte> _connections = new();
    private readonly List<Socket> _listeners = [];
    private readonly List<Task> _acceptLoops = [];
    // Set once the server is disposed and every accepted connection has ended
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _open;
    private int _disposed;

    public WebServer(string listenAddress, ServerCertificate? certificate, Func<WebServerRequest, CancellationToken, Task> handler, NativeLogger? logger, WebServerLimits? limits = null)
    {
        _address = ListenAddress.Parse(listenAddress);
        if (_address.Secure && certificate is null) throw new ArgumentException($"'{listenAddress}' is https, so it needs a certificate.", nameof(certificate));
        if (!_address.Secure && certificate is not null) throw new ArgumentException($"'{listenAddress}' is http, so a certificate would not be used. Use https://.", nameof(certificate));
        _certificate = certificate;
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _logger = logger;
        Limits = limits ?? new WebServerLimits();
        _stopping = _cts.Token;
    }

    public WebServerLimits Limits { get; }

    public bool Secure => _address.Secure;

    /// <summary>The port listened on; the one the system chose when the address gave port 0.</summary>
    public int Port { get; private set; }

    /// <summary>Connections open now.</summary>
    public int OpenConnections => Volatile.Read(ref _open);

    internal CancellationToken Stopping => _stopping;

    /// <summary>Opens the listening sockets. Throws if the port can't be used.</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_listeners.Count > 0) throw new InvalidOperationException("The server is already started.");
        int port = _address.Port;
        try
        {
            for (int i = 0; i < _address.Addresses.Count; i++)
            {
                IPAddress ip = _address.Addresses[i];
                Socket? socket = Bind(ip, port, required: i == 0);
                if (socket is null) continue;
                if (port == 0) port = ((IPEndPoint)socket.LocalEndPoint!).Port; // the rest share the port the first got
                _listeners.Add(socket);
            }
        }
        catch
        {
            foreach (Socket socket in _listeners) socket.Dispose();
            _listeners.Clear();
            throw;
        }
        Port = port;
        foreach (Socket socket in _listeners) _acceptLoops.Add(Task.Run(() => AcceptLoopAsync(socket)));
    }

    /// <summary>
    /// Binds one listening socket. "Every address" is one dual-mode IPv6 socket, or IPv4 when the system has IPv6 but
    /// can't bind it (as in some containers). A second loopback address (::1) that can't be bound is skipped.
    /// </summary>
    private static Socket? Bind(IPAddress ip, int port, bool required)
    {
        Socket socket = new(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            if (ip.Equals(IPAddress.IPv6Any)) socket.DualMode = true;
            socket.Bind(new IPEndPoint(ip, port));
            socket.Listen(512);
            return socket;
        }
        catch (SocketException) when (ip.Equals(IPAddress.IPv6Any))
        {
            socket.Dispose();
            return Bind(IPAddress.Any, port, required);
        }
        catch (SocketException) when (!required)
        {
            socket.Dispose();
            return null;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task AcceptLoopAsync(Socket listener)
    {
        CancellationToken stopping = _stopping;
        while (!stopping.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await listener.AcceptAsync(stopping).ConfigureAwait(false);
            }
            catch (Exception) when (stopping.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException ex) when (IsConnectionError(ex.SocketErrorCode))
            {
                // One queued connection the peer reset or dropped before it was accepted (Windows reports these from
                // the accept): nothing is wrong with the listener, so the next one is taken at once. A pause here
                // would let anyone stall the listener by resetting connections faster than the pauses end
                continue;
            }
            catch (SocketException ex)
            {
                // The system is out of handles or buffers for a moment
                _logger?.Log(LogLevel.Debug, $"Accepting a connection failed: {ex.SocketErrorCode}");
                // A short pause, so a failure that repeats can't spin this loop
                if (!await PauseAsync(stopping).ConfigureAwait(false)) break;
                continue;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                // Not expected from an accept; logged, and the loop goes on so the server keeps listening
                _logger?.Log(LogLevel.Error, $"Accepting a connection failed: {ex.Message}", ex);
                if (!await PauseAsync(stopping).ConfigureAwait(false)) break;
                continue;
            }

            try
            {
                Admit(socket);
            }
            catch (Exception ex)
            {
                // Not expected either: the connection is dropped, the loop goes on
                _logger?.Log(LogLevel.Error, $"Taking a connection failed: {ex.Message}", ex);
                socket.Dispose();
            }
        }
    }

    /// <summary>Errors an accept reports for one queued connection, not for the listener.</summary>
    internal static bool IsConnectionError(SocketError error)
        => error is SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.NetworkReset or SocketError.TimedOut;

    /// <summary>A short wait before the next accept; false when the server is stopping.</summary>
    private static async Task<bool> PauseAsync(CancellationToken stopping)
    {
        try
        {
            await Task.Delay(50, stopping).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Counts an accepted connection within the limits and serves it, or closes it when a limit is reached.</summary>
    private void Admit(Socket socket)
    {
        if (Interlocked.Increment(ref _open) > Limits.MaxConnections)
        {
            ReleaseOpen();
            _logger?.Log(LogLevel.Debug, $"Refused a connection from {socket.RemoteEndPoint}: {Limits.MaxConnections} are open.");
            socket.Dispose();
            return;
        }
        IPAddress? address;
        try
        {
            address = AddressOf(socket.RemoteEndPoint as IPEndPoint);
        }
        catch
        {
            ReleaseOpen();
            throw;
        }
        if (!TryCountAddress(address))
        {
            ReleaseOpen();
            _logger?.Log(LogLevel.Debug, $"Refused a connection from {socket.RemoteEndPoint}: {Limits.MaxConnectionsPerAddress} are open from that address.");
            socket.Dispose();
            return;
        }
        // ServeAsync catches everything itself and gives the counts back in its finally
        _ = Task.Run(() => ServeAsync(socket, address));
    }

    /// <summary>One connection fewer is open; the last one to end after DisposeAsync lets it finish.</summary>
    private void ReleaseOpen()
    {
        if (Interlocked.Decrement(ref _open) == 0 && Volatile.Read(ref _disposed) != 0) _drained.TrySetResult();
    }

    // ----- Per address: open connections and body bytes being read -----

    private readonly Lock _addressGate = new();
    private readonly Dictionary<IPAddress, (int Connections, long BodyBytes)> _byAddress = [];
    private long _bodyBytes;

    /// <summary>
    /// The address a connection counts under for the per-address limits: an IPv4 client on a dual-mode socket counts as
    /// its IPv4 address, an IPv6 client as its /64 network (the address with its last 64 bits set to 0).
    /// </summary>
    internal static IPAddress? AddressOf(IPEndPoint? remote) => remote is null ? null : CountedAs(remote.Address);

    /// <summary>See <see cref="AddressOf"/>.</summary>
    internal static IPAddress CountedAs(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) return address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address;
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        bytes[8..].Clear();
        return new IPAddress(bytes);
    }

    /// <summary>Counts a new connection for its address; false when the address already has the most it may.</summary>
    private bool TryCountAddress(IPAddress? address)
    {
        if (address is null) return true;
        lock (_addressGate)
        {
            (int connections, long bodyBytes) = _byAddress.GetValueOrDefault(address);
            if (Limits.MaxConnectionsPerAddress > 0 && connections >= Limits.MaxConnectionsPerAddress) return false;
            _byAddress[address] = (connections + 1, bodyBytes);
            return true;
        }
    }

    private void UncountAddress(IPAddress? address)
    {
        if (address is null) return;
        lock (_addressGate)
        {
            (int connections, long bodyBytes) = _byAddress.GetValueOrDefault(address);
            if (connections <= 1 && bodyBytes <= 0) _byAddress.Remove(address);
            else _byAddress[address] = (connections - 1, bodyBytes);
        }
    }

    /// <summary>Open connections counted under an address (see <see cref="AddressOf"/>), for tests.</summary>
    internal int ConnectionsFrom(IPAddress address)
    {
        lock (_addressGate) return _byAddress.GetValueOrDefault(CountedAs(address)).Connections;
    }

    /// <summary>Body bytes being read now, over every connection, for tests.</summary>
    internal long BodyBytesInFlight => Interlocked.Read(ref _bodyBytes);

    /// <summary>
    /// Takes room for more of a body being read, within <see cref="WebServerLimits.MaxBodyBytesInFlight"/> and
    /// <see cref="WebServerLimits.MaxBodyBytesPerAddress"/>. False when there isn't any; nothing is taken then.
    /// </summary>
    internal bool TryReserveBody(IPAddress? address, long bytes)
    {
        if (bytes <= 0) return true;
        lock (_addressGate)
        {
            if (_bodyBytes + bytes > Limits.MaxBodyBytesInFlight) return false;
            if (address is not null)
            {
                (int connections, long bodyBytes) = _byAddress.GetValueOrDefault(address);
                if (Limits.MaxBodyBytesPerAddress > 0 && bodyBytes + bytes > Limits.MaxBodyBytesPerAddress) return false;
                _byAddress[address] = (connections, bodyBytes + bytes);
            }
            _bodyBytes += bytes;
            return true;
        }
    }

    /// <summary>Gives back room <see cref="TryReserveBody"/> took.</summary>
    internal void ReleaseBody(IPAddress? address, long bytes)
    {
        if (bytes <= 0) return;
        lock (_addressGate)
        {
            _bodyBytes -= bytes;
            if (address is null) return;
            (int connections, long bodyBytes) = _byAddress.GetValueOrDefault(address);
            if (connections <= 0 && bodyBytes - bytes <= 0) _byAddress.Remove(address);
            else _byAddress[address] = (connections, bodyBytes - bytes);
        }
    }

    private async Task ServeAsync(Socket socket, IPAddress? address)
    {
        IPEndPoint? remote = null;
        WebConnection? connection = null;
        Stream? stream = null;
        try
        {
            // Inside the try, so a socket the peer already broke still gives its counts back below
            socket.NoDelay = true;
            remote = socket.RemoteEndPoint as IPEndPoint;
            stream = new NetworkStream(socket, ownsSocket: true);
            if (_certificate is not null)
            {
                SslStream ssl = new(stream, leaveInnerStreamOpen: false);
                stream = ssl;
                using CancellationTokenSource handshake = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
                handshake.CancelAfter(Limits.HandshakeTimeout);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = _certificate.Context,
                    ClientCertificateRequired = false,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                }, handshake.Token).ConfigureAwait(false);
            }

            connection = new WebConnection(this, socket, stream, remote, address);
            _connections[connection] = 0;
            if (_stopping.IsCancellationRequested) return;
            await connection.RunAsync(_handler).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException
                                       or System.Security.Authentication.AuthenticationException)
        {
            // The client went away, was too slow, failed TLS, or the server is stopping
        }
        catch (Exception ex)
        {
            _logger?.Log(LogLevel.Error, $"A connection from {remote} failed: {ex.Message}", ex);
        }
        finally
        {
            try
            {
                if (connection is not null)
                {
                    _connections.TryRemove(connection, out _);
                    connection.Dispose();
                }
                else if (stream is not null)
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    socket.Dispose();
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or System.Security.Authentication.AuthenticationException)
            {
                // Closing a connection that already broke
            }
            finally
            {
                UncountAddress(address);
                ReleaseOpen();
            }
        }
    }

    internal void LogHandlerFailure(WebServerRequest request, Exception ex)
        => _logger?.Log(LogLevel.Error, $"Handling {request.Method} {request.PathForLog} failed: {ex.Message}", ex);

    internal void LogBodyRefused(IPEndPoint? remote, string reason)
        => _logger?.Log(LogLevel.Debug, $"Stopped reading a request body from {remote}: {reason}");

    internal void LogRefused(IPEndPoint? remote, int status, string? reason)
        => _logger?.Log(LogLevel.Debug, $"Refused a request from {remote} with {status}: {reason}");

    /// <summary>
    /// Stops listening and closes every connection, WebSockets included, then waits up to 5 seconds for the accept
    /// loops and up to 5 more for the connections' handlers to end, so a handler that keeps running past that is the
    /// only one that can outlive this call.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        foreach (Socket socket in _listeners) socket.Dispose();
        foreach (WebConnection connection in _connections.Keys) connection.Abort();
        try { await Task.WhenAll(_acceptLoops).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or ObjectDisposedException or SocketException) { }
        catch (Exception ex)
        {
            // The loops catch everything themselves; logged in case that ever changes, so stopping still goes on
            _logger?.Log(LogLevel.Error, $"An accept loop failed: {ex.Message}", ex);
        }
        // Connections accepted just before the loops ended are aborted too, then their handlers are waited for
        foreach (WebConnection connection in _connections.Keys) connection.Abort();
        if (Volatile.Read(ref _open) == 0) _drained.TrySetResult();
        try { await _drained.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (TimeoutException) { _logger?.Log(LogLevel.Warning, $"{Volatile.Read(ref _open)} connection(s) were still ending when the server stopped."); }
        _certificate?.Dispose();
        _cts.Dispose();
    }
}

using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace SimpleDiscordNet.Web;

/// <summary>
/// One client connection: reads requests one after another (keep-alive), hands each to the handler and makes sure each
/// gets exactly one reply. Bytes the client sent past the current request stay in the buffer for the next one.
/// A connection whose request body wasn't fully read, or that broke a rule, is closed after the reply.
/// </summary>
internal sealed class WebConnection : IDisposable
{
    private const int ReadChunk = 16 * 1024;
    private static readonly TimeSpan LingerTime = TimeSpan.FromSeconds(2);
    private const long LingerBytes = 64L * 1024 * 1024;
    private static readonly byte[] HeaderEnd = "\r\n\r\n"u8.ToArray();

    private readonly WebServer _server;
    private readonly Socket _socket;
    private readonly Stream _stream;
    private readonly CancellationTokenSource _timer;
    private byte[] _buffer;
    private int _start;
    private int _end;
    private bool _upgraded;
    private int _disposed;

    public WebConnection(WebServer server, Socket socket, Stream stream, IPEndPoint? remote, IPAddress? address = null)
    {
        _server = server;
        _socket = socket;
        _stream = stream;
        Remote = remote;
        Address = address;
        _timer = CancellationTokenSource.CreateLinkedTokenSource(server.Stopping);
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Min(ReadChunk, server.Limits.MaxHeaderBytes + 4));
    }

    public IPEndPoint? Remote { get; }

    /// <summary>The address the connection counts under for the per-address limits.</summary>
    internal IPAddress? Address { get; }

    internal WebServer Server => _server;

    internal WebServerLimits Limits => _server.Limits;

    /// <summary>Bytes received past the end of the current request's head (pipelined data or the start of its body).</summary>
    internal int Buffered => _end - _start;

    /// <summary>For tests: the bytes the head reader has handed to its two scans (the end of the head, a bare LF), added up over every read; linear in the head's size, not quadratic.</summary>
    internal long HeadBytesScanned { get; private set; }

    /// <summary>
    /// True once a request on this connection was authenticated (<see cref="WebServerRequest.MarkAuthenticated"/>): from
    /// then on it waits <see cref="WebServerLimits.IdleTimeout"/> between requests, before that
    /// <see cref="WebServerLimits.UnauthenticatedIdleTimeout"/>.
    /// </summary>
    internal bool Authenticated { get; set; }

    public async Task RunAsync(Func<WebServerRequest, CancellationToken, Task> handler)
    {
        for (int served = 0; served < Limits.MaxRequestsPerConnection; served++)
        {
            HttpRequestHead? head = await ReadHeadAsync(first: served == 0).ConfigureAwait(false);
            if (head is null) return;

            WebServerRequest request = new(this, head);
            // The last request the connection may serve: its reply says the connection closes
            if (served == Limits.MaxRequestsPerConnection - 1) request.KeepAlive = false;
            try
            {
                try
                {
                    await handler(request, _server.Stopping).ConfigureAwait(false);
                }
                catch (RequestBodyRefusedException refused) when (!request.Responded)
                {
                    request.KeepAlive = false;
                    _server.LogRefused(Remote, refused.Status, refused.Message);
                    await request.RespondAsync(refused.Status, ReadOnlyMemory<byte>.Empty, null,
                        refused.Status == 503 ? [new("Retry-After", "1")] : null).ConfigureAwait(false);
                    await LingerAsync().ConfigureAwait(false); // the rest of the body may still be coming
                    return;
                }
                catch (Exception ex) when (!request.Responded && !_upgraded && ex is not (IOException or OperationCanceledException or ObjectDisposedException))
                {
                    _server.LogHandlerFailure(request, ex);
                    request.KeepAlive = false;
                    await request.RespondAsync(500, "{\"message\":\"500: Internal Server Error\",\"code\":0}"u8.ToArray(), "application/json").ConfigureAwait(false);
                }
            }
            finally
            {
                // The request is done: the room its body took is free again
                request.ReleaseBody();
            }

            if (_upgraded) return;
            if (!request.Responded)
            {
                request.KeepAlive = false;
                await request.RespondAsync(500, ReadOnlyMemory<byte>.Empty, null).ConfigureAwait(false);
            }
            if (!request.BodyDone)
            {
                await LingerAsync().ConfigureAwait(false);
                return;
            }
            if (!request.KeepAlive) return;
        }
    }

    /// <summary>
    /// Closing a socket that still has unread data makes the system send a reset, and the client may then lose the
    /// reply it was sent. So after a reply that left part of the request unread, this side stops sending and drops
    /// what the client still sends, for a short time, before the connection closes.
    /// </summary>
    private async Task LingerAsync()
    {
        try
        {
            _socket.Shutdown(SocketShutdown.Send);
            byte[] scratch = ArrayPool<byte>.Shared.Rent(ReadChunk);
            try
            {
                Arm(LingerTime);
                long dropped = 0;
                int read;
                while (dropped < LingerBytes && (read = await _stream.ReadAsync(scratch, _timer.Token).ConfigureAwait(false)) > 0) dropped += read;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The client closed or the time is up: close now
        }
    }

    /// <summary>
    /// Waits for and reads the next request head. Null when the client closed the connection between requests, or
    /// after a broken request was answered.
    /// </summary>
    private async Task<HttpRequestHead?> ReadHeadAsync(bool first)
    {
        // A new connection and a request already under way get the header limit; a kept-alive connection the idle limit,
        // shorter while nothing on it was authenticated
        bool started = Buffered > 0;
        Arm(first || started ? Limits.HeaderTimeout : Authenticated ? Limits.IdleTimeout : Limits.UnauthenticatedIdleTimeout ?? Limits.IdleTimeout);
        int scanned = 0;
        int lfChecked = 0; // bytes from _start already checked for a bare LF, so each byte is checked once
        while (true)
        {
            HeadBytesScanned += _end - _start - scanned;
            int at = _buffer.AsSpan(_start + scanned, _end - _start - scanned).IndexOf(HeaderEnd);
            if (at >= 0)
            {
                int headLength = scanned + at;
                if (headLength > Limits.MaxHeaderBytes)
                {
                    // The pool may hand out a larger buffer than asked for, so the limit is checked here too
                    await RefuseAsync(431, "Headers too large").ConfigureAwait(false);
                    return null;
                }
                ReadOnlySpan<byte> headBytes = _buffer.AsSpan(_start, headLength);
                _start += headLength + HeaderEnd.Length;
                if (!HttpRequestHead.TryParse(headBytes, Limits.MaxHeaderCount, out HttpRequestHead? head, out int status, out string? error))
                {
                    await RefuseAsync(status, error).ConfigureAwait(false);
                    return null;
                }
                Disarm();
                return head;
            }

            // A bare LF ends a line for lenient servers; refuse it as soon as it shows up instead of waiting for the limit
            ReadOnlySpan<byte> seen = _buffer.AsSpan(_start, _end - _start);
            HeadBytesScanned += seen.Length - lfChecked;
            int bareLf = BareLineFeed(seen, lfChecked);
            if (bareLf >= 0)
            {
                await RefuseAsync(400, "Bare LF").ConfigureAwait(false);
                return null;
            }
            lfChecked = seen.Length;
            scanned = Math.Max(0, _end - _start - (HeaderEnd.Length - 1));
            if (_end - _start >= Limits.MaxHeaderBytes)
            {
                await RefuseAsync(431, "Headers too large").ConfigureAwait(false);
                return null;
            }

            int read = await FillAsync(Limits.MaxHeaderBytes + HeaderEnd.Length).ConfigureAwait(false);
            if (read == 0)
            {
                if (started || Buffered > 0) _server.LogRefused(Remote, 0, "Closed in the middle of a request");
                return null;
            }
            if (!started)
            {
                started = true;
                Arm(Limits.HeaderTimeout);
            }
        }
    }

    /// <summary>
    /// The first LF at or after <paramref name="from"/> that doesn't follow a CR (the byte before
    /// <paramref name="from"/> is still looked at, for a CR that came in the read before), or -1.
    /// </summary>
    internal static int BareLineFeed(ReadOnlySpan<byte> bytes, int from)
    {
        while (true)
        {
            int lf = bytes[from..].IndexOf((byte)'\n');
            if (lf < 0) return -1;
            lf += from;
            if (lf == 0 || bytes[lf - 1] != (byte)'\r') return lf;
            from = lf + 1;
        }
    }

    /// <summary>Answers a broken request and closes the connection.</summary>
    private async Task RefuseAsync(int status, string? reason)
    {
        _server.LogRefused(Remote, status, reason);
        await WriteResponseAsync(status, ReadOnlyMemory<byte>.Empty, null, null, close: true, head: false).ConfigureAwait(false);
        await LingerAsync().ConfigureAwait(false);
    }

    /// <summary>Reads more bytes into the buffer, growing it up to <paramref name="limit"/>. Returns 0 at the end of the stream.</summary>
    internal async ValueTask<int> FillAsync(int limit)
    {
        if (_start > 0 && (_end == _buffer.Length || _start == _end))
        {
            Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
            _end -= _start;
            _start = 0;
        }
        if (_end == _buffer.Length)
        {
            if (_buffer.Length >= limit) return -1;
            byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Min(_buffer.Length * 2, limit));
            Buffer.BlockCopy(_buffer, 0, larger, 0, _end);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = larger;
        }
        int read = await _stream.ReadAsync(_buffer.AsMemory(_end), _timer.Token).ConfigureAwait(false);
        _end += read;
        return read;
    }

    /// <summary>Copies up to <paramref name="into"/>.Length buffered bytes out, reading from the stream if none are buffered.</summary>
    internal async ValueTask<int> ReadAsync(Memory<byte> into)
    {
        if (Buffered == 0)
        {
            // Large bodies go straight from the stream, without passing through the buffer
            if (into.Length >= ReadChunk) return await _stream.ReadAsync(into, _timer.Token).ConfigureAwait(false);
            int read = await FillAsync(int.MaxValue).ConfigureAwait(false);
            if (read <= 0) return 0;
        }
        int count = Math.Min(Buffered, into.Length);
        _buffer.AsMemory(_start, count).CopyTo(into);
        _start += count;
        return count;
    }

    /// <summary>
    /// Reads one CRLF-ended line (for chunk sizes and trailers), without the CRLF, refusing lines over
    /// <paramref name="maxLength"/>, bare LF and bare CR. Null at the end of the stream or on a bad line.
    /// </summary>
    internal async ValueTask<string?> ReadLineAsync(int maxLength)
    {
        int scanned = 0;
        while (true)
        {
            ReadOnlySpan<byte> seen = _buffer.AsSpan(_start, _end - _start);
            int lf = seen[scanned..].IndexOf((byte)'\n');
            if (lf >= 0)
            {
                lf += scanned;
                if (lf == 0 || seen[lf - 1] != (byte)'\r' || lf - 1 > maxLength) return null;
                // A CR anywhere else in the line is a bare CR, which some servers read as a line end
                if (seen[..(lf - 1)].Contains((byte)'\r')) return null;
                string line = Encoding.Latin1.GetString(seen[..(lf - 1)]);
                _start += lf + 1;
                return line;
            }
            if (seen.Length > maxLength + 1) return null;
            scanned = seen.Length;
            int read = await FillAsync(Math.Max(maxLength + 2, ReadChunk)).ConfigureAwait(false);
            if (read <= 0) return null;
        }
    }

    internal async ValueTask WriteAsync(ReadOnlyMemory<byte> data)
    {
        Arm(Limits.TransferTimeout);
        await _stream.WriteAsync(data, _timer.Token).ConfigureAwait(false);
        await _stream.FlushAsync(_timer.Token).ConfigureAwait(false);
        Disarm();
    }

    /// <summary>
    /// Writes a whole reply: status line, headers, then the body unless the request was HEAD. A 1xx, 204 or 304 reply
    /// has no body and, as RFC 9110 requires, no Content-Length. <paramref name="keepAliveHeader"/> adds
    /// "Connection: keep-alive", which an HTTP/1.0 client needs to keep the connection open.
    /// </summary>
    internal async Task WriteResponseAsync(int status, ReadOnlyMemory<byte> body, string? contentType, IReadOnlyList<KeyValuePair<string, string>>? headers, bool close, bool head,
        bool keepAliveHeader = false)
    {
        bool noBody = status is < 200 or 204 or 304;
        if (noBody) body = ReadOnlyMemory<byte>.Empty;
        StringBuilder text = new(256);
        text.Append("HTTP/1.1 ").Append(status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(ReasonPhrase(status)).Append("\r\n");
        if (contentType is not null && !noBody && IsSafeHeaderValue(contentType)) text.Append("Content-Type: ").Append(contentType).Append("\r\n");
        if (!noBody) text.Append("Content-Length: ").Append(body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        if (headers is not null)
        {
            foreach (KeyValuePair<string, string> header in headers)
            {
                if (HttpRequestHead.IsToken(Encoding.ASCII.GetBytes(header.Key)) && IsSafeHeaderValue(header.Value)
                    && !string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                    text.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
            }
        }
        if (close) text.Append("Connection: close\r\n");
        else if (keepAliveHeader) text.Append("Connection: keep-alive\r\n");
        text.Append("\r\n");

        byte[] start = Encoding.Latin1.GetBytes(text.ToString());
        if (head || body.IsEmpty)
        {
            await WriteAsync(start).ConfigureAwait(false);
            return;
        }
        if (body.Length <= 8 * 1024)
        {
            // One write for small replies, so they go out in one packet
            byte[] all = ArrayPool<byte>.Shared.Rent(start.Length + body.Length);
            try
            {
                start.CopyTo(all, 0);
                body.CopyTo(all.AsMemory(start.Length));
                await WriteAsync(all.AsMemory(0, start.Length + body.Length)).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(all);
            }
            return;
        }
        Arm(Limits.TransferTimeout);
        await _stream.WriteAsync(start, _timer.Token).ConfigureAwait(false);
        await _stream.WriteAsync(body, _timer.Token).ConfigureAwait(false);
        await _stream.FlushAsync(_timer.Token).ConfigureAwait(false);
        Disarm();
    }

    /// <summary>
    /// Answers a WebSocket handshake with 101 and returns the WebSocket. From here the connection belongs to it, with
    /// no time limits but the WebSocket's own pings.
    /// </summary>
    internal async Task<WebSocket> UpgradeAsync(string key)
    {
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        byte[] response = Encoding.ASCII.GetBytes(
            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n");
        await WriteAsync(response).ConfigureAwait(false);
        _upgraded = true;
        Disarm();
        return WebSocket.CreateFromStream(_stream, new WebSocketCreationOptions
        {
            IsServer = true,
            KeepAliveInterval = Limits.WebSocketKeepAlive,
        });
    }

    private static bool IsSafeHeaderValue(string value)
    {
        foreach (char c in value)
        {
            if ((c < 0x20 && c != '\t') || c == 0x7F || c > 0xFF) return false;
        }
        return true;
    }

    internal static string ReasonPhrase(int status) => status switch
    {
        100 => "Continue",
        101 => "Switching Protocols",
        200 => "OK",
        201 => "Created",
        202 => "Accepted",
        204 => "No Content",
        304 => "Not Modified",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        408 => "Request Timeout",
        409 => "Conflict",
        411 => "Length Required",
        413 => "Content Too Large",
        414 => "URI Too Long",
        415 => "Unsupported Media Type",
        417 => "Expectation Failed",
        426 => "Upgrade Required",
        429 => "Too Many Requests",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        502 => "Bad Gateway",
        503 => "Service Unavailable",
        504 => "Gateway Timeout",
        505 => "HTTP Version Not Supported",
        _ => "Status"
    };

    /// <summary>Starts the time limit for the next read or write.</summary>
    internal void Arm(TimeSpan limit)
    {
        if (!_timer.TryReset()) throw new OperationCanceledException(_timer.Token);
        _timer.CancelAfter(limit);
    }

    internal void Disarm() => _timer.TryReset();

    /// <summary>Closes the connection at once, for example when the server stops.</summary>
    public void Abort()
    {
        try { _timer.Cancel(); }
        catch (ObjectDisposedException) { }
        try { _stream.Dispose(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _stream.Dispose(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        _timer.Dispose();
        byte[] buffer = _buffer;
        _buffer = [];
        ArrayPool<byte>.Shared.Return(buffer);
    }
}

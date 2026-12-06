using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;

namespace SimpleDiscordNet.Web;

/// <summary>
/// One request on a <see cref="WebServer"/>. The handler sees the headers first and reads the body only if it wants
/// it, so a request can be refused (for a missing key, say) before its body is read. Each request gets one reply:
/// <see cref="RespondAsync"/> or, for a WebSocket handshake, <see cref="AcceptWebSocketAsync"/>.
/// </summary>
internal sealed class WebServerRequest
{
    private static readonly byte[] Continue = "HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray();

    private readonly WebConnection _connection;
    private readonly HttpRequestHead _head;
    private bool _bodyRead;
    private bool _continueSent;

    internal WebServerRequest(WebConnection connection, HttpRequestHead head)
    {
        _connection = connection;
        _head = head;
        KeepAlive = !head.Close;
        BodyDone = !head.HasBody;
    }

    public string Method => _head.Method;

    /// <summary>Path and query exactly as sent.</summary>
    public string Target => _head.Target;

    /// <summary>The path as sent, still percent-encoded.</summary>
    public string Path => _head.Path;

    /// <summary>The query with its leading '?', or empty.</summary>
    public string Query => _head.Query;

    public IPEndPoint? Remote => _connection.Remote;

    public bool HasBody => _head.HasBody;

    /// <summary>The body's declared length, or null when chunked or absent.</summary>
    public long? ContentLength => _head.ContentLength;

    public bool Responded { get; private set; }

    /// <summary>
    /// False once the connection is to close after this reply. A handler may set it to false itself, for example after
    /// refusing a caller: set before <see cref="RespondAsync"/>, the reply says Connection: close; either way the
    /// connection closes once the reply is sent and no further request is read from it.
    /// </summary>
    internal bool KeepAlive { get; set; }

    /// <summary>
    /// Tells the server this request proved who sent it (a valid key or session), so its connection may then wait
    /// <see cref="WebServerLimits.IdleTimeout"/> for the next request rather than
    /// <see cref="WebServerLimits.UnauthenticatedIdleTimeout"/>. It holds for the rest of the connection.
    /// </summary>
    internal void MarkAuthenticated() => _connection.Authenticated = true;

    /// <summary>True once nothing of this request's body is left unread, so the next request can follow.</summary>
    internal bool BodyDone { get; private set; }

    /// <summary>The path for logs, without the query, cut short, and with an interaction's or webhook's token hidden.</summary>
    internal string PathForLog => Hosting.HostRouteGuard.ForLog(Path);

    /// <summary>A header's value, or null. Names ignore case.</summary>
    public string? Header(string name) => _head[name];

    /// <summary>True for a WebSocket handshake: GET with Upgrade: websocket, Connection: Upgrade and version 13.</summary>
    public bool IsWebSocketRequest
        => Method == "GET" && _head.HasToken("Upgrade", "websocket") && _head.HasToken("Connection", "upgrade");

    /// <summary>
    /// Reads the whole body. Returns null when it is larger than <paramref name="maxBytes"/>; the connection is then
    /// closed after the reply, because the rest of the body was not read. An empty array when there is no body.
    /// <para>
    /// Memory is taken as the body arrives, not for its declared length, and counted against the server's limits on
    /// bodies being read (<see cref="WebServerLimits.MaxBodyBytesInFlight"/>, <see cref="WebServerLimits.MaxBodyBytesPerAddress"/>)
    /// until the request is answered; going over throws <see cref="RequestBodyRefusedException"/> (503). The body must
    /// keep up with <see cref="WebServerLimits.MinBodyBytesPerSecond"/> after <see cref="WebServerLimits.BodyGrace"/>, or
    /// the read is cancelled and the connection closed.
    /// </para>
    /// </summary>
    public async Task<byte[]?> ReadBodyAsync(int maxBytes)
    {
        try
        {
            return await ReadBodyCoreAsync(maxBytes).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_armedByRate && !_connection.Server.Stopping.IsCancellationRequested)
        {
            // The time that ran out was the one the slowest allowed rate gave (not the transfer limit): the log says so
            _connection.Server.LogBodyRefused(_connection.Remote, "it arrived too slowly");
            throw;
        }
    }

    private async Task<byte[]?> ReadBodyCoreAsync(int maxBytes)
    {
        if (_bodyRead) throw new InvalidOperationException("The body was already read.");
        _bodyRead = true;
        if (!_head.HasBody)
        {
            BodyDone = true;
            return [];
        }

        if (_head.ContentLength is { } length && length > maxBytes)
        {
            KeepAlive = false;
            return null;
        }
        if (_head.ContentLength is { } exact)
        {
            byte[] body = new byte[Reserve((int)Math.Min(exact, FirstBodyBuffer))];
            // Only once there is room for the body: a client that waits for "100 Continue" isn't asked to send it for a 503
            await SendContinueAsync().ConfigureAwait(false);
            _bodyStarted = Environment.TickCount64;
            int filled = 0;
            while (filled < exact)
            {
                if (filled == body.Length)
                {
                    // Grown as the body arrives, doubling up to its declared length
                    int larger = (int)Math.Min(exact, (long)body.Length * 2);
                    Reserve(larger - body.Length);
                    Array.Resize(ref body, larger);
                }
                ArmForBody(filled);
                int read = await _connection.ReadAsync(body.AsMemory(filled)).ConfigureAwait(false);
                if (read <= 0) throw new IOException("The client closed the connection in the middle of the body.");
                filled += read;
            }
            _connection.Disarm();
            BodyDone = true;
            return body;
        }
        return await ReadChunkedAsync(maxBytes).ConfigureAwait(false);
    }

    private const int FirstBodyBuffer = 16 * 1024;
    private long _bodyStarted;
    private bool _armedByRate; // the time now running for the body is the one the slowest allowed rate gave
    private long _reserved;

    /// <summary>Takes room for <paramref name="bytes"/> more of the body from the server's limits, or throws 503.</summary>
    private int Reserve(int bytes)
    {
        if (!_connection.Server.TryReserveBody(_connection.Address, bytes))
        {
            KeepAlive = false;
            throw new RequestBodyRefusedException(503, "Too many request bodies are being read at once.");
        }
        _reserved += bytes;
        return bytes;
    }

    private void Unreserve(int bytes)
    {
        _reserved -= bytes;
        _connection.Server.ReleaseBody(_connection.Address, bytes);
    }

    /// <summary>Gives back the room the body took; called once the request is answered.</summary>
    internal void ReleaseBody()
    {
        long reserved = _reserved;
        _reserved = 0;
        _connection.Server.ReleaseBody(_connection.Address, reserved);
    }

    /// <summary>
    /// Starts the time limit for the next read of the body: the transfer limit, or less when the body would fall behind
    /// the slowest rate allowed. A body already behind is cut off.
    /// </summary>
    private void ArmForBody(long received)
    {
        WebServerLimits limits = _connection.Limits;
        long allowedMs = (long)limits.BodyGrace.TotalMilliseconds + received * 1000 / Math.Max(1, limits.MinBodyBytesPerSecond);
        long leftMs = _bodyStarted + allowedMs - Environment.TickCount64;
        if (leftMs <= 0)
        {
            _connection.Server.LogBodyRefused(_connection.Remote, "it arrived too slowly");
            throw new IOException("The request body arrived too slowly.");
        }
        _armedByRate = leftMs < (long)limits.TransferTimeout.TotalMilliseconds;
        _connection.Arm(TimeSpan.FromMilliseconds(Math.Min(leftMs, (long)limits.TransferTimeout.TotalMilliseconds)));
    }

    /// <summary>
    /// Reads a chunked body: hex size lines, data, CRLF after each chunk, then optional trailers and an empty line. The
    /// first buffer is at most <paramref name="maxBytes"/> (and at most 16 KiB), so a small body's limit also bounds the
    /// room it takes before any data arrived.
    /// </summary>
    private async Task<byte[]?> ReadChunkedAsync(int maxBytes)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Clamp(maxBytes, 1, FirstBodyBuffer));
        int length = 0;
        try
        {
            Reserve(buffer.Length);
            await SendContinueAsync().ConfigureAwait(false); // after the room is taken, as for a body with a length
            _bodyStarted = Environment.TickCount64;
            while (true)
            {
                ArmForBody(length);
                string? sizeLine = await _connection.ReadLineAsync(1024).ConfigureAwait(false);
                if (sizeLine is null) return BadBody();
                int extension = sizeLine.IndexOf(';', StringComparison.Ordinal);
                // RFC 9112 allows spaces and tabs (BWS) between the size and an extension's ';', nowhere else
                string hex = extension < 0 ? sizeLine : sizeLine[..extension].TrimEnd(' ', '\t');
                if (hex.Length is 0 or > 8 || !int.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int size) || size < 0)
                    return BadBody();
                if (size == 0) break;
                if (length + (long)size > maxBytes)
                {
                    KeepAlive = false;
                    return null;
                }
                int end = length + size;
                while (length < end)
                {
                    if (length == buffer.Length)
                    {
                        // Grown as the data arrives, not when a chunk's size is announced
                        byte[] larger = ArrayPool<byte>.Shared.Rent((int)Math.Min((long)buffer.Length * 2, maxBytes));
                        try
                        {
                            Reserve(larger.Length);
                        }
                        catch
                        {
                            ArrayPool<byte>.Shared.Return(larger);
                            throw;
                        }
                        buffer.AsSpan(0, length).CopyTo(larger);
                        ArrayPool<byte>.Shared.Return(buffer);
                        Unreserve(buffer.Length);
                        buffer = larger;
                    }
                    ArmForBody(length);
                    int read = await _connection.ReadAsync(buffer.AsMemory(length, Math.Min(end, buffer.Length) - length)).ConfigureAwait(false);
                    if (read <= 0) throw new IOException("The client closed the connection in the middle of the body.");
                    length += read;
                }
                string? after = await _connection.ReadLineAsync(0).ConfigureAwait(false);
                if (after is not "") return BadBody();
            }

            // Trailers are read and dropped, within the header limits
            int trailers = 0;
            int trailerBytes = 0;
            while (true)
            {
                string? line = await _connection.ReadLineAsync(_connection.Limits.MaxHeaderBytes).ConfigureAwait(false);
                if (line is null) return BadBody();
                if (line.Length == 0) break;
                trailerBytes += line.Length + 2;
                if (++trailers > _connection.Limits.MaxHeaderCount || trailerBytes > _connection.Limits.MaxHeaderBytes || line[0] is ' ' or '\t' || line.IndexOf(':') <= 0)
                    return BadBody();
            }
            _connection.Disarm();
            BodyDone = true;
            return buffer.AsSpan(0, length).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private byte[]? BadBody() => throw new BadRequestBodyException();

    private async Task SendContinueAsync()
    {
        if (!_head.ExpectsContinue || _continueSent) return;
        _continueSent = true;
        await _connection.WriteAsync(Continue).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends the reply. Headers with characters that could split the reply are dropped. Content-Length is set, except
    /// on a 1xx, 204 or 304 reply, which has no body. An HTTP/1.0 request that asked to keep the connection open is told
    /// it stays open (Connection: keep-alive).
    /// </summary>
    public async Task RespondAsync(int status, ReadOnlyMemory<byte> body, string? contentType, IReadOnlyList<KeyValuePair<string, string>>? headers = null)
    {
        if (Responded) throw new InvalidOperationException("This request was already answered.");
        Responded = true;
        if (!BodyDone) KeepAlive = false; // the unread body would be taken for the next request
        await _connection.WriteResponseAsync(status, body, contentType, headers, close: !KeepAlive, head: Method == "HEAD",
            keepAliveHeader: KeepAlive && !_head.IsHttp11).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes room for <paramref name="bytes"/> more from the server's limits on request bodies, for copies of the body
    /// the handler makes (a decrypted or rewritten body), held until the request is answered like the body itself.
    /// False when there isn't room; nothing is taken then, and the connection closes after the reply.
    /// </summary>
    internal bool TryReserveMore(long bytes)
    {
        if (bytes <= 0) return true;
        if (!_connection.Server.TryReserveBody(_connection.Address, bytes))
        {
            KeepAlive = false;
            return false;
        }
        _reserved += bytes;
        return true;
    }

    /// <summary>
    /// Accepts a WebSocket handshake (check <see cref="IsWebSocketRequest"/> first). Refuses with 400 and returns null
    /// when the handshake is incomplete, has a body, or the client sent data before the 101 reply.
    /// </summary>
    public async Task<WebSocket?> AcceptWebSocketAsync()
    {
        if (Responded) throw new InvalidOperationException("This request was already answered.");
        string? key = Header("Sec-WebSocket-Key");
        bool keyOk = key is not null && IsWebSocketKey(key.Trim());
        if (!IsWebSocketRequest || !keyOk || Header("Sec-WebSocket-Version")?.Trim() != "13" || _head.HasBody || _connection.Buffered > 0)
        {
            KeepAlive = false;
            await RespondAsync(400, ReadOnlyMemory<byte>.Empty, null,
                [new("Sec-WebSocket-Version", "13")]).ConfigureAwait(false);
            return null;
        }
        Responded = true;
        return await _connection.UpgradeAsync(key!.Trim()).ConfigureAwait(false);
    }

    /// <summary>A WebSocket key is 16 random bytes in base64.</summary>
    private static bool IsWebSocketKey(string key)
    {
        Span<byte> bytes = stackalloc byte[18];
        return key.Length == 24 && Convert.TryFromBase64String(key, bytes, out int written) && written == 16;
    }
}

/// <summary>
/// A body the server stops reading, answered with <see cref="Status"/> before the connection closes. A handler that
/// catches IOException must let this one through (or answer it itself), so the client gets the answer.
/// </summary>
internal class RequestBodyRefusedException(int status, string message) : IOException(message)
{
    public int Status { get; } = status;
}

/// <summary>A chunked body that breaks the format. The server answers 400 and closes the connection.</summary>
internal sealed class BadRequestBodyException() : RequestBodyRefusedException(400, "The request body is malformed.");
